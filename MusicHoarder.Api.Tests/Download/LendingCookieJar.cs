using MusicHoarder.Api.Download.Cookies;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>A jar that counts how often its cookies were taken; without a path it has none to give.</summary>
internal sealed class LendingCookieJar(string? path) : IYtDlpCookieJar
{
    public int Acquired { get; private set; }

    public Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct)
    {
        Acquired++;
        if (path is null)
            return Task.FromResult<YtDlpCookieLease?>(null);
        File.WriteAllText(path, "# Netscape HTTP Cookie File\n");
        return Task.FromResult<YtDlpCookieLease?>(new YtDlpCookieLease(path, _ => Task.CompletedTask));
    }

    public Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> DeleteUploadedAsync(CancellationToken ct) => throw new NotSupportedException();
}
