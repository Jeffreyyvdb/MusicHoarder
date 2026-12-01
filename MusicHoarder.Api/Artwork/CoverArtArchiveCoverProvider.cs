using MusicHoarder.Api.CoverArtArchive;
using MusicHoarder.Api.Providers;

namespace MusicHoarder.Api.Artwork;

public sealed class CoverArtArchiveCoverProvider(
    ICoverArtArchiveClient coverArtArchive,
    CoverImageDownloader downloader) : ICoverArtProvider
{
    public string ModuleId => ProviderModuleIds.CoverArtArchive;
    public string Source => "coverartarchive";

    public bool CanHandle(ExternalCoverArtQuery query) =>
        !string.IsNullOrWhiteSpace(query.MusicBrainzReleaseId)
        || !string.IsNullOrWhiteSpace(query.MusicBrainzReleaseGroupId);

    public async Task<FetchedCoverArt?> FetchAsync(ExternalCoverArtQuery query, CancellationToken ct = default)
    {
        var image = !string.IsNullOrWhiteSpace(query.MusicBrainzReleaseId)
            ? await coverArtArchive.GetReleaseFrontAsync(query.MusicBrainzReleaseId, ct)
            : null;
        if (image is null && !string.IsNullOrWhiteSpace(query.MusicBrainzReleaseGroupId))
            image = await coverArtArchive.GetReleaseGroupFrontAsync(query.MusicBrainzReleaseGroupId, ct);

        return image is null ? null : downloader.Validate(image.Bytes, image.ContentType, Source);
    }
}
