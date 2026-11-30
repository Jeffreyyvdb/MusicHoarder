namespace MusicHoarder.Api.Download.Cookies;

public sealed record YouTubeCookieCheckView(
    string State,
    DateTimeOffset CheckedAtUtc,
    string? AccountName,
    string? ChannelHandle,
    string? Email,
    string? Error);

/// <summary>What the Settings card shows. Never carries a cookie's name or value.</summary>
public sealed record YouTubeCookieStatus(
    string Source,
    DateTime? UploadedAtUtc,
    DateTime? RefreshedAtUtc,
    DateTime? FileModifiedAtUtc,
    int CookieCount,
    DateTimeOffset? SignInExpiresAtUtc,
    bool HasSignIn,
    YouTubeCookieCheckView? Check);

public enum YouTubeCookieReplaceOutcome { Saved, Invalid, SignedOut }

public sealed record YouTubeCookieReplaceResult(YouTubeCookieReplaceOutcome Outcome, string? Error, YouTubeCookieStatus? Status);

/// <summary>The admin's view of the YouTube cookies: status, replace after validation, remove.</summary>
public sealed class YouTubeCookieService(IYtDlpCookieJar jar, IYouTubeCookieChecker checker)
{
    public const int MaxContentChars = 512 * 1024;

    public async Task<YouTubeCookieStatus> GetStatusAsync(bool forceCheck, CancellationToken ct)
    {
        var snapshot = await jar.GetSnapshotAsync(ct);
        var check = snapshot.Cookies.Count == 0 ? null : await checker.CheckAsync(snapshot.Cookies, forceCheck, ct);
        return ToStatus(snapshot, check);
    }

    public async Task<YouTubeCookieReplaceResult> ReplaceAsync(string? content, CancellationToken ct)
    {
        if (content is { Length: > MaxContentChars })
            return Invalid("That is too large to be a cookies file.");

        var parsed = NetscapeCookies.Parse(content);
        if (!parsed.Ok)
            return Invalid(parsed.Error!);
        if (!parsed.Cookies.Any(c => NetscapeCookies.IsYouTube(c.Domain)))
            return Invalid("No youtube.com cookies found in this export.");
        if (!NetscapeCookies.HasSignIn(parsed.Cookies))
            return Invalid("These cookies are not signed in to YouTube. Sign in, then export them again.");

        var check = await checker.CheckAsync(parsed.Cookies, force: true, ct);
        if (check.State == YouTubeSignInState.SignedOut)
            return new YouTubeCookieReplaceResult(YouTubeCookieReplaceOutcome.SignedOut, "YouTube says these cookies are signed out.", null);

        await jar.SaveUploadedAsync(parsed.Cookies, ct);
        var snapshot = await jar.GetSnapshotAsync(ct);
        return new YouTubeCookieReplaceResult(YouTubeCookieReplaceOutcome.Saved, null, ToStatus(snapshot, check));
    }

    public async Task<YouTubeCookieStatus> RemoveUploadedAsync(CancellationToken ct)
    {
        await jar.DeleteUploadedAsync(ct);
        return await GetStatusAsync(forceCheck: false, ct);
    }

    private static YouTubeCookieReplaceResult Invalid(string error) =>
        new(YouTubeCookieReplaceOutcome.Invalid, error, null);

    private static YouTubeCookieStatus ToStatus(CookieSnapshot snapshot, YouTubeCookieCheck? check) =>
        new(
            snapshot.Source switch
            {
                CookieSource.Uploaded => "uploaded",
                CookieSource.File => "file",
                _ => "none",
            },
            snapshot.UploadedAtUtc,
            snapshot.RefreshedAtUtc,
            snapshot.FileModifiedAtUtc,
            snapshot.Cookies.Count,
            NetscapeCookies.SignInExpiry(snapshot.Cookies),
            NetscapeCookies.HasSignIn(snapshot.Cookies),
            check is null ? null : new YouTubeCookieCheckView(
                check.State switch
                {
                    YouTubeSignInState.SignedIn => "signedIn",
                    YouTubeSignInState.SignedOut => "signedOut",
                    _ => "unknown",
                },
                check.CheckedAtUtc, check.AccountName, check.ChannelHandle, check.Email, check.Error));
}
