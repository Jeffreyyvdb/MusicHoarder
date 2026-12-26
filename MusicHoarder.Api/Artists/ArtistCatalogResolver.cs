using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Deezer;
using MusicHoarder.Api.Matching;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Artists;

/// <summary>What the resolver knows about a library artist's catalog counterpart.</summary>
/// <param name="Candidates">The catalog artists of a similar name, offered for a manual pick while unproven.</param>
public sealed record ArtistCatalogResolution(ArtistCatalogLink Link, IReadOnlyList<DeezerArtistCandidate> Candidates)
{
    /// <summary>Only a proven or a chosen link may offer a discography.</summary>
    public bool IsTrusted => Link.Status is ArtistCatalogLinkStatus.Linked or ArtistCatalogLinkStatus.Chosen
        && !string.IsNullOrEmpty(Link.DeezerArtistId);
}

/// <summary>
/// Decides which catalog artist a library artist is. A search for a name always answers, and two
/// artists share names all the time, so a candidate is accepted only when its catalog lists something
/// the owner already has from this artist (<see cref="ArtistDiscography.ProvesIdentity"/>). Anything
/// less is <see cref="ArtistCatalogLinkStatus.Unconfirmed"/>: the page shows the candidates and a
/// person picks one, rather than offering a stranger's catalog for download.
/// </summary>
public sealed class ArtistCatalogResolver(
    MusicHoarderDbContext db,
    IDeezerCatalogService deezer,
    IOptions<MusicEnricherOptions> options,
    ILogger<ArtistCatalogResolver> logger)
{
    /// <summary>How many same-name candidates have their catalogs read before giving up.</summary>
    private const int MaxCandidatesToProve = 3;

    /// <summary>How long an unproven answer stands before the catalog is asked again.</summary>
    private static readonly TimeSpan UnprovenRetry = TimeSpan.FromDays(3);

    public async Task<ArtistCatalogResolution> ResolveAsync(
        string artistName, IReadOnlyList<ArtistSongFacts> ownedByArtist, CancellationToken ct)
    {
        var key = KeyOf(artistName);
        var now = DateTime.UtcNow;
        var link = await db.ArtistCatalogLinks.FirstOrDefaultAsync(l => l.ArtistKey == key, ct);

        if (link is { Status: ArtistCatalogLinkStatus.Linked or ArtistCatalogLinkStatus.Chosen })
            return new ArtistCatalogResolution(link, []);

        // Inside the retry window nothing is re-proven. A not-found answer needs no search at all;
        // an unconfirmed one still shows its candidates.
        var waiting = link is not null && link.NextCheckAfterUtc is { } next && next > now;
        if (waiting && link!.Status == ArtistCatalogLinkStatus.NotFound)
            return new ArtistCatalogResolution(link, []);

        IReadOnlyList<DeezerArtistCandidate> candidates;
        try
        {
            candidates = await CandidatesAsync(artistName, ct);
        }
        catch (HttpRequestException ex)
        {
            // No answer is not "not found": nothing is stored, so the next visit asks again.
            logger.LogWarning(ex, "Deezer could not be searched for artist {Artist}", artistName);
            return new ArtistCatalogResolution(
                link ?? new ArtistCatalogLink { ArtistKey = key, Status = ArtistCatalogLinkStatus.NotFound }, []);
        }
        if (waiting)
            return new ArtistCatalogResolution(link!, candidates);

        DeezerArtistCandidate? proven = null;
        var listingFailed = false;
        foreach (var candidate in candidates.Take(MaxCandidatesToProve))
        {
            var releases = await deezer.GetArtistReleasesAsync(candidate.Id!, ct);
            listingFailed |= releases is null;
            if (releases is null || !ArtistDiscography.ProvesIdentity(releases, ownedByArtist)) continue;
            proven = candidate;
            break;
        }

        link ??= db.ArtistCatalogLinks.Add(new ArtistCatalogLink { ArtistKey = key }).Entity;
        link.CheckedAtUtc = now;

        if (candidates.Count == 0)
        {
            link.Status = ArtistCatalogLinkStatus.NotFound;
            link.NextCheckAfterUtc = now + UnprovenRetry;
            return new ArtistCatalogResolution(await SaveAsync(link, ct), candidates);
        }

        if (proven is not null)
        {
            Apply(link, proven, ArtistCatalogLinkStatus.Linked, now);
            link = await SaveAsync(link, ct);
            logger.LogInformation("Linked artist {Artist} to Deezer artist {DeezerId} ({Name})",
                artistName, proven.Id, proven.Name);
            return new ArtistCatalogResolution(link, []);
        }

        // Keep the likeliest candidate's face for the page, but not its id: unproven means untrusted.
        link.Status = ArtistCatalogLinkStatus.Unconfirmed;
        link.DeezerArtistId = null;
        link.Name = candidates[0].Name;
        link.PictureUrl = candidates[0].PictureUrlLarge ?? candidates[0].PictureUrl;
        link.Fans = candidates[0].Fans;
        // A candidate whose releases could not be read was not ruled out, so it is tried again next time.
        link.NextCheckAfterUtc = listingFailed ? null : now + UnprovenRetry;
        return new ArtistCatalogResolution(await SaveAsync(link, ct), candidates);
    }

    /// <summary>The stored key of an artist, cut to the column: a credit of dozens of performers is longer.</summary>
    private static string KeyOf(string artistName) =>
        TitleNormalizer.NormalizeForSearch(artistName).Truncate(ArtistCatalogLink.MaxKeyLength)!;

    /// <summary>Saves the link. When another visit stored this artist first, its link is the answer.</summary>
    private async Task<ArtistCatalogLink> SaveAsync(ArtistCatalogLink link, CancellationToken ct)
    {
        var entry = db.Entry(link);
        var isNew = entry.State == EntityState.Added;
        try
        {
            await db.SaveChangesAsync(ct);
            return link;
        }
        catch (DbUpdateException) when (isNew)
        {
            entry.State = EntityState.Detached;
            var stored = await db.ArtistCatalogLinks.FirstOrDefaultAsync(l => l.ArtistKey == link.ArtistKey, ct);
            if (stored is null) throw;
            return stored;
        }
    }

    /// <summary>
    /// The same-name candidates as unconfirmed, for a caller whose library may not decide the link.
    /// Links are instance-wide and were proven against the library owner's songs, so this neither reads
    /// a stored one (it would say what that library holds) nor proves or stores anything.
    /// </summary>
    public async Task<ArtistCatalogResolution> CandidatesOnlyAsync(string artistName, CancellationToken ct)
    {
        var key = KeyOf(artistName);
        IReadOnlyList<DeezerArtistCandidate> candidates;
        try
        {
            candidates = await CandidatesAsync(artistName, ct);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Deezer could not be searched for artist {Artist}", artistName);
            candidates = [];
        }
        var likeliest = candidates.Count > 0 ? candidates[0] : null;
        return new ArtistCatalogResolution(
            new ArtistCatalogLink
            {
                ArtistKey = key,
                Status = likeliest is null ? ArtistCatalogLinkStatus.NotFound : ArtistCatalogLinkStatus.Unconfirmed,
                Name = likeliest?.Name,
                PictureUrl = likeliest?.PictureUrlLarge ?? likeliest?.PictureUrl,
                Fans = likeliest?.Fans ?? 0,
            },
            candidates);
    }

    /// <summary>A person's pick wins over any search, and is never re-checked.</summary>
    public async Task<ArtistCatalogLink?> ChooseAsync(string artistName, string deezerArtistId, CancellationToken ct)
    {
        var artist = await deezer.GetArtistAsync(deezerArtistId, ct);
        if (artist is null) return null;

        var key = KeyOf(artistName);
        var link = await db.ArtistCatalogLinks.FirstOrDefaultAsync(l => l.ArtistKey == key, ct)
            ?? db.ArtistCatalogLinks.Add(new ArtistCatalogLink { ArtistKey = key }).Entity;
        var chosen = artist with { Id = artist.Id ?? deezerArtistId };
        Apply(link, chosen, ArtistCatalogLinkStatus.Chosen, DateTime.UtcNow);
        var saved = await SaveAsync(link, ct);
        if (saved != link)
        {
            Apply(saved, chosen, ArtistCatalogLinkStatus.Chosen, DateTime.UtcNow);
            await db.SaveChangesAsync(ct);
        }
        return saved;
    }

    /// <summary>Same-name catalog artists, the exact spelling first, then the most followed.</summary>
    private async Task<IReadOnlyList<DeezerArtistCandidate>> CandidatesAsync(string artistName, CancellationToken ct)
    {
        var key = TitleNormalizer.NormalizeForSearch(artistName);
        if (key.Length == 0)
            return [];

        var threshold = options.Value.IdentityArtistThreshold;
        var found = await deezer.SearchArtistCandidatesAsync(artistName, ct);
        return found
            .Where(c => !string.IsNullOrEmpty(c.Id) && ArtistNameMatch.SameSpelling(artistName, c.Name, threshold))
            .OrderByDescending(c => TitleNormalizer.NormalizeForSearch(c.Name) == key)
            .ThenByDescending(c => c.Fans)
            .ToList();
    }

    private static void Apply(ArtistCatalogLink link, DeezerArtistCandidate artist, ArtistCatalogLinkStatus status, DateTime now)
    {
        link.Status = status;
        link.DeezerArtistId = artist.Id;
        link.Name = artist.Name;
        link.PictureUrl = artist.PictureUrlLarge ?? artist.PictureUrl;
        link.Fans = artist.Fans;
        link.CheckedAtUtc = now;
        link.NextCheckAfterUtc = null;
    }
}
