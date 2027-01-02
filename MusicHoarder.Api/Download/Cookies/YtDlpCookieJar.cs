using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Logging;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Download.Cookies;

public enum CookieSource { None, Uploaded, File }

public sealed record CookieSnapshot(
    CookieSource Source,
    IReadOnlyList<YtCookie> Cookies,
    DateTime? UploadedAtUtc,
    DateTime? RefreshedAtUtc,
    DateTime? FileModifiedAtUtc);

/// <summary>
/// A per-invocation copy of the cookies for yt-dlp's <c>--cookies</c>. yt-dlp rewrites that file on
/// exit with the cookies YouTube refreshed during the run, and a read-only mount would crash it, so it
/// always gets its own writable copy. Disposing hands the rewritten copy back to the jar, then deletes it.
/// </summary>
public sealed class YtDlpCookieLease(string path, Func<string, Task> onDispose) : IAsyncDisposable
{
    public string Path { get; } = path;

    public async ValueTask DisposeAsync()
    {
        try { await onDispose(Path).ConfigureAwait(false); }
        finally
        {
            try { File.Delete(Path); }
            catch { /* best effort: temp files age out anyway */ }
        }
    }
}

/// <summary>
/// The instance's YouTube cookies, which sign yt-dlp in as the account that uploaded them. A search or
/// playlist read for anyone but the library owner always goes without them: a flat listing does not tell
/// which of its videos are private. A probe or download for them uses the cookies only after YouTube asked
/// the server to sign in, and catalog playback uses them for everybody; all three take only a video that is
/// open to everybody (<see cref="YouTubeVisibility"/>), checked on the same run that reads it.
/// </summary>
public interface IYtDlpCookieJar
{
    /// <summary>A lease on a writable copy of the cookies, or null when there are none (yt-dlp then runs anonymously).</summary>
    Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct);

    Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct);

    Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct);

    /// <summary>Removes the uploaded cookies (the configured file, if any, applies again). False when none were stored.</summary>
    Task<bool> DeleteUploadedAsync(CancellationToken ct);
}

/// <summary>
/// Where yt-dlp's cookies come from: the uploaded row first, else the file named by
/// <c>MusicEnricher:YtDlpCookiesPath</c>, else none. Cookies yt-dlp refreshes are persisted back to the
/// uploaded row, so the session does not age out; the configured file is never written to.
/// </summary>
public sealed class YtDlpCookieJar(
    IServiceScopeFactory scopeFactory,
    IOptions<MusicEnricherOptions> options,
    ILogger<YtDlpCookieJar> logger) : IYtDlpCookieJar
{
    private sealed record Stored(string Content, IReadOnlyList<YtCookie> Cookies, DateTime UploadedAtUtc, DateTime? RefreshedAtUtc);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _loaded;
    private Stored? _stored;
    private int _generation;

    public async Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct)
    {
        try
        {
            return await TryAcquireAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A broken cookie store must cost the run its login, not the run.
            logger.LogWarning(ex, "Could not prepare the yt-dlp cookies; running without them");
            return null;
        }
    }

    private async Task<YtDlpCookieLease?> TryAcquireAsync(CancellationToken ct)
    {
        var (stored, generation) = await LoadAsync(ct).ConfigureAwait(false);
        if (stored is not null)
        {
            var temp = NewTempPath();
            await WriteTempAsync(temp, stored.Content, ct).ConfigureAwait(false);
            return new YtDlpCookieLease(temp, path => WriteBackAsync(path, stored.Cookies, generation));
        }

        var configured = options.Value.YtDlpCookiesPath;
        if (string.IsNullOrWhiteSpace(configured))
            return null;
        if (!File.Exists(configured))
        {
            logger.LogWarning("YtDlpCookiesPath is set but the file does not exist: {Path}", LogSanitizer.ForLog(configured));
            return null;
        }

        var copy = NewTempPath();
        File.Copy(configured, copy, overwrite: true);
        RestrictToOwner(copy);
        return new YtDlpCookieLease(copy, _ => Task.CompletedTask);
    }

    public async Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        var (stored, _) = await LoadAsync(ct).ConfigureAwait(false);
        if (stored is not null)
            return new CookieSnapshot(CookieSource.Uploaded, stored.Cookies, stored.UploadedAtUtc, stored.RefreshedAtUtc, null);

        var configured = options.Value.YtDlpCookiesPath;
        if (string.IsNullOrWhiteSpace(configured) || !File.Exists(configured))
            return new CookieSnapshot(CookieSource.None, [], null, null, null);

        var parsed = NetscapeCookies.Parse(await File.ReadAllTextAsync(configured, ct).ConfigureAwait(false));
        return new CookieSnapshot(CookieSource.File, parsed.Cookies, null, null, File.GetLastWriteTimeUtc(configured));
    }

    public async Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteRowAsync(NetscapeCookies.Serialize(cookies), DateTime.UtcNow, refreshedAtUtc: null, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteUploadedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var row = await Row(db.YouTubeCookieJars).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (row is null)
                return false;
            db.YouTubeCookieJars.Remove(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            _generation++;
            _stored = null;
            _loaded = true;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(Stored? Stored, int Generation)> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_loaded)
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
                var row = await Row(db.YouTubeCookieJars).AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);
                // A null Content is a row the key ring can no longer open: it counts as no upload.
                _stored = row is { Content: { Length: > 0 } content } ? ToStored(content, row.UploadedAtUtc, row.RefreshedAtUtc) : null;
                _loaded = true;
            }
            return (_stored, _generation);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteBackAsync(string path, IReadOnlyList<YtCookie> handedOut, int generation)
    {
        try
        {
            var parsed = NetscapeCookies.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false));
            if (!parsed.Ok || !NetscapeCookies.HasSignIn(parsed.Cookies) || NetscapeCookies.SameCookies(parsed.Cookies, handedOut))
                return;

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // An upload or removal since the lease was taken is newer than anything yt-dlp refreshed.
                if (generation != _generation || _stored is null)
                    return;
                await WriteRowAsync(NetscapeCookies.Serialize(parsed.Cookies), _stored.UploadedAtUtc, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(false);
                logger.LogInformation("Stored the YouTube cookies yt-dlp refreshed ({Count} cookies)", parsed.Cookies.Count);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not store the cookies yt-dlp refreshed");
        }
    }

    /// <summary>Caller holds the gate.</summary>
    private async Task WriteRowAsync(string content, DateTime uploadedAtUtc, DateTime? refreshedAtUtc, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        var row = await Row(db.YouTubeCookieJars).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            row = new YouTubeCookieJar();
            db.YouTubeCookieJars.Add(row);
        }
        row.Content = content;
        row.UploadedAtUtc = uploadedAtUtc;
        row.RefreshedAtUtc = refreshedAtUtc;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        _generation++;
        _stored = ToStored(content, uploadedAtUtc, refreshedAtUtc);
        _loaded = true;
    }

    /// <summary>
    /// The singleton row by its key. Unfiltered, EF warns on every start that First() may pick any row.
    /// </summary>
    private static IQueryable<YouTubeCookieJar> Row(DbSet<YouTubeCookieJar> jars) =>
        jars.Where(j => j.Id == YouTubeCookieJar.SingletonId);

    private static Stored ToStored(string content, DateTime uploadedAtUtc, DateTime? refreshedAtUtc) =>
        new(content, NetscapeCookies.Parse(content).Cookies, uploadedAtUtc, refreshedAtUtc);

    private static string NewTempPath() => Path.Combine(Path.GetTempPath(), $"yt-cookies-{Guid.NewGuid():N}.txt");

    private static async Task WriteTempAsync(string path, string content, CancellationToken ct)
    {
        var streamOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, streamOptions);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
    }

    private static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch { /* the copy is still usable */ }
    }
}
