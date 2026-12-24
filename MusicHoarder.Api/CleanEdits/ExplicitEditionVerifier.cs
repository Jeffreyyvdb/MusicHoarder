using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.CleanEdits;

/// <summary>The catalogs did not answer, so nothing is known about the file: try again later rather than reject it.</summary>
public sealed class ExplicitCheckUnavailableException(string message) : Exception(message);

/// <summary>Decides whether a downloaded file may replace a song that was found to be a clean edit.</summary>
public interface IExplicitEditionVerifier
{
    /// <summary>
    /// Null when <paramref name="path"/> is proven to be the explicit original of <paramref name="song"/>,
    /// else why it was turned down. Throws <see cref="ExplicitCheckUnavailableException"/> when the
    /// catalogs could not be asked.
    /// </summary>
    Task<string?> RejectReasonAsync(SongMetadata song, CleanEditVerdict found, string path, CancellationToken ct);
}

internal sealed class ExplicitEditionVerifier(CleanEditChecker checker) : IExplicitEditionVerifier
{
    public async Task<string?> RejectReasonAsync(SongMetadata song, CleanEditVerdict found, string path, CancellationToken ct)
    {
        var outcome = await checker.CheckAsync(
            new CleanEditSubject(song.Artist!, song.Title!, song.Isrc, song.DurationMs / 1000.0, path), ct);
        if (outcome.Failure == CheckFailure.Catalog)
            throw new ExplicitCheckUnavailableException("the preview catalogs did not answer");

        return outcome.Verdict switch
        {
            CleanEditVerdict.Explicit => null,
            // No clean edition is sold, so the two editions cannot be compared. The song was flagged for
            // muted words against the explicit preview, and this file has none against the same preview.
            CleanEditVerdict.NoCleanEdition when found == CleanEditVerdict.MutedWords => null,
            CleanEditVerdict.CleanMaster => "the downloaded file is also the clean edit",
            CleanEditVerdict.MutedWords => "the downloaded file also has muted words",
            CleanEditVerdict.Failed => "the downloaded file could not be read",
            _ => "the downloaded file could not be proven to be the explicit version",
        };
    }
}
