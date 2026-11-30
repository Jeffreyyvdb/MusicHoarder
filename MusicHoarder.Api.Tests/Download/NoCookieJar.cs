using MusicHoarder.Api.Download.Cookies;

namespace MusicHoarder.Api.Tests.Download;

/// <summary>A jar with no cookies: yt-dlp runs anonymously.</summary>
internal sealed class NoCookieJar : IYtDlpCookieJar
{
    public Task<YtDlpCookieLease?> AcquireAsync(CancellationToken ct) => Task.FromResult<YtDlpCookieLease?>(null);

    public Task<CookieSnapshot> GetSnapshotAsync(CancellationToken ct) =>
        Task.FromResult(new CookieSnapshot(CookieSource.None, [], null, null, null));

    public Task SaveUploadedAsync(IReadOnlyList<YtCookie> cookies, CancellationToken ct) => Task.CompletedTask;

    public Task<bool> DeleteUploadedAsync(CancellationToken ct) => Task.FromResult(false);
}
