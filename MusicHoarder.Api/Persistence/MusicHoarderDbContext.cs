using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Spotify;
namespace MusicHoarder.Api.Persistence;

public class MusicHoarderDbContext : DbContext
{
    private readonly ICurrentUserAccessor? _currentUser;

    /// <summary>
    /// Used by EF design-time tooling and tests that don't need query-filter scoping.
    /// Pass an <see cref="ICurrentUserAccessor"/> in production for multi-tenant filtering.
    /// </summary>
    public MusicHoarderDbContext(DbContextOptions options) : base(options)
    {
    }

    public MusicHoarderDbContext(DbContextOptions options, ICurrentUserAccessor currentUser)
        : base(options)
    {
        _currentUser = currentUser;
    }

    /// <summary>
    /// The constructor DI uses: the two above plus the protector that encrypts credential columns
    /// (<see cref="Persistence.SpotifySettings"/>' tokens and client secret). Contexts made without
    /// one (tests, design-time tooling) store those columns as given.
    /// </summary>
    public MusicHoarderDbContext(
        DbContextOptions options, ICurrentUserAccessor currentUser, ISecretColumnProtector secretProtector)
        : base(options)
    {
        _currentUser = currentUser;
        _secretProtector = secretProtector;
    }

    private readonly ISecretColumnProtector? _secretProtector;

    /// <summary>
    /// The user the query filters scope to. EF reads a context member in a filter again for every
    /// query, as a parameter, so one compiled model (and one compiled query per shape) serves every
    /// account. Capturing the id in <see cref="OnModelCreating"/> instead meant a model per account,
    /// built on that account's first request after each restart (about a second) and every query
    /// compiled again for it.
    /// </summary>
    private Guid FilterUserId => _currentUser?.UserId ?? Guid.Empty;

    /// <summary>
    /// The owner id enforced by the EF global query filter on this context, or <c>null</c> when the
    /// context was constructed without an <see cref="ICurrentUserAccessor"/> (unfiltered). Used by
    /// raw SQL queries that must mirror the exact tenancy scope of LINQ queries.
    /// </summary>
    internal Guid? CurrentFilterUserId => _currentUser is null ? null : FilterUserId;

    /// <summary>
    /// Used by <see cref="UserAwareModelCacheKeyFactory"/> to vary the compiled-model cache by exactly what
    /// <see cref="OnModelCreating"/> captures for the query filters: whether there is an accessor. A context
    /// with no accessor sees every row; one with an accessor sees the rows of <see cref="FilterUserId"/>
    /// (<see cref="Guid.Empty"/> when nobody is signed in). Keying both alike let whichever was built first
    /// decide what the other could read.
    /// </summary>
    internal string ModelCacheKeySegment =>
        (_currentUser is null ? "unfiltered" : "filtered")
        // The protector is baked into the model as a value converter, so a context must never
        // share a cached model with one built for another protector (or for none). Production has
        // one protector (a singleton), so this adds no models there.
        + (_secretProtector is null
            ? ":plain"
            : ":protected-" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_secretProtector));

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ReplaceService<IModelCacheKeyFactory, UserAwareModelCacheKeyFactory>();
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        SyncSongPresenceFlags();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        SyncSongPresenceFlags();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Ensures every UPDATE that modifies a large text column (fingerprint or lyrics) also writes
    /// its derived presence boolean(s) in the same SQL statement. Prevents concurrent writes
    /// (e.g. non-empty → cleared → non-empty across two contexts where the second context's
    /// tracked boolean appears unchanged) from ever leaving a flag out of sync with its text.
    /// </summary>
    private void SyncSongPresenceFlags()
    {
        foreach (var entry in ChangeTracker.Entries<SongMetadata>())
        {
            if (entry.State != EntityState.Modified)
                continue;

            if (entry.Property(s => s.Fingerprint).IsModified)
                entry.Property(s => s.HasFingerprint).IsModified = true;

            if (entry.Property(s => s.PlainLyrics).IsModified)
            {
                entry.Property(s => s.HasPlainLyrics).IsModified = true;
                entry.Property(s => s.HasNonBlankPlainLyrics).IsModified = true;
            }

            if (entry.Property(s => s.SyncedLyrics).IsModified)
            {
                entry.Property(s => s.HasSyncedLyrics).IsModified = true;
                entry.Property(s => s.HasNonBlankSyncedLyrics).IsModified = true;
            }

            if (entry.Property(s => s.TranscribedSyncedLyrics).IsModified
                || entry.Property(s => s.TranscribedPlainLyrics).IsModified)
            {
                // Write both transcription columns alongside HasTranscribedLyrics so a concurrent
                // write to the other column cannot leave the combined boolean out of sync.
                entry.Property(s => s.TranscribedSyncedLyrics).IsModified = true;
                entry.Property(s => s.TranscribedPlainLyrics).IsModified = true;
                entry.Property(s => s.HasTranscribedLyrics).IsModified = true;
            }

            if (entry.Property(s => s.Artist).IsModified
                || entry.Property(s => s.AlbumArtist).IsModified)
            {
                // Write both artist columns alongside NormalizedArtistKey so a concurrent
                // write to the other column cannot leave the combined key out of sync.
                entry.Property(s => s.Artist).IsModified = true;
                entry.Property(s => s.AlbumArtist).IsModified = true;
                entry.Property(s => s.NormalizedArtistKey).IsModified = true;
            }

            if (entry.Property(s => s.Album).IsModified)
                entry.Property(s => s.NormalizedAlbumKey).IsModified = true;

            if (entry.Property(s => s.Artists).IsModified)
                entry.Property(s => s.NormalizedArtistCredits).IsModified = true;

            if (entry.Property(s => s.Title).IsModified)
                entry.Property(s => s.NormalizedTitleKey).IsModified = true;

            if (entry.Property(s => s.FileName).IsModified)
                entry.Property(s => s.NormalizedFileName).IsModified = true;

            if (entry.Property(s => s.DestinationPath).IsModified)
                entry.Property(s => s.NormalizedDestinationFileName).IsModified = true;
        }
    }

    public DbSet<SongMetadata> Songs { get; set; } = null!;
    public DbSet<AudioAsset> AudioAssets { get; set; } = null!;
    public DbSet<AudioAssetComparison> AudioAssetComparisons { get; set; } = null!;
    public DbSet<SongDuplicateLink> SongDuplicateLinks { get; set; } = null!;
    public DbSet<ArtistAlias> ArtistAliases { get; set; } = null!;
    public DbSet<DedupDismissal> DedupDismissals { get; set; } = null!;
    public DbSet<InboxNameSuggestion> InboxNameSuggestions { get; set; } = null!;
    public DbSet<InboxNameSuggestionSet> InboxNameSuggestionSets { get; set; } = null!;
    public DbSet<SongProviderAttempt> SongProviderAttempts { get; set; } = null!;
    public DbSet<SongMusicVideo> SongMusicVideos { get; set; } = null!;
    public DbSet<SongVideoCandidateSet> SongVideoCandidateSets { get; set; } = null!;
    public DbSet<CanonicalAlbum> CanonicalAlbums { get; set; } = null!;
    public DbSet<AlbumCoverFetchAttempt> AlbumCoverFetchAttempts { get; set; } = null!;
    public DbSet<ArtistImage> ArtistImages { get; set; } = null!;
    public DbSet<CanonicalAlbumTrack> CanonicalAlbumTracks { get; set; } = null!;
    public DbSet<CanonicalAlbumQualityGrade> CanonicalAlbumQualityGrades { get; set; } = null!;
    public DbSet<AlbumCompletionState> AlbumCompletionStates { get; set; } = null!;
    public DbSet<SongMetadataChange> SongMetadataChanges { get; set; } = null!;
    public DbSet<SongQualityGrade> SongQualityGrades { get; set; } = null!;
    public DbSet<CleanEditCheck> CleanEditChecks { get; set; } = null!;
    public DbSet<GraderComparisonRun> GraderComparisonRuns { get; set; } = null!;
    public DbSet<GraderTrialLabel> GraderTrialLabels { get; set; } = null!;
    public DbSet<DirectoryPreference> DirectoryPreferences { get; set; } = null!;
    public DbSet<SpotifySettings> SpotifySettings { get; set; } = null!;
    public DbSet<UserScrobbleSettings> UserScrobbleSettings { get; set; } = null!;
    public DbSet<ScrobbleOutboxItem> ScrobbleOutboxItems { get; set; } = null!;
    public DbSet<SpotifyTrackLibraryMatch> SpotifyTrackLibraryMatches { get; set; } = null!;
    public DbSet<SpotifyLikeMirror> SpotifyLikeMirrors { get; set; } = null!;
    public DbSet<WishlistSource> WishlistSources { get; set; } = null!;
    public DbSet<WishlistItem> WishlistItems { get; set; } = null!;
    public DbSet<FollowedArtist> FollowedArtists { get; set; } = null!;
    public DbSet<FollowedArtistRelease> FollowedArtistReleases { get; set; } = null!;
    public DbSet<SongReport> SongReports { get; set; } = null!;
    public DbSet<ArtistCatalogLink> ArtistCatalogLinks { get; set; } = null!;
    public DbSet<ExportedPlaylist> ExportedPlaylists { get; set; } = null!;
    public DbSet<WishlistSourceTrack> WishlistSourceTracks { get; set; } = null!;
    public DbSet<Playlist> Playlists { get; set; } = null!;
    public DbSet<PlaylistEntry> PlaylistEntries { get; set; } = null!;
    public DbSet<RuntimeSettings> RuntimeSettings { get; set; } = null!;
    public DbSet<InstanceSetting> InstanceSettings { get; set; } = null!;
    public DbSet<ProviderModuleSetting> ProviderModuleSettings { get; set; } = null!;
    public DbSet<YouTubeCookieJar> YouTubeCookieJars { get; set; } = null!;
    public DbSet<IngestRun> IngestRuns { get; set; } = null!;
    public DbSet<LibraryWriteEvent> LibraryWriteEvents { get; set; } = null!;
    public DbSet<EnrichmentSnapshot> EnrichmentSnapshots { get; set; } = null!;
    public DbSet<EnrichmentSnapshotSong> EnrichmentSnapshotSongs { get; set; } = null!;
    public DbSet<SongShare> SongShares { get; set; } = null!;
    public DbSet<ShareVisit> ShareVisits { get; set; } = null!;
    public DbSet<LibraryShareGrant> LibraryShareGrants { get; set; } = null!;
    public DbSet<UserSongState> UserSongStates { get; set; } = null!;
    public DbSet<ListeningEvent> ListeningEvents { get; set; } = null!;
    public DbSet<SongSkip> SongSkips { get; set; } = null!;
    public DbSet<PlaybackSession> PlaybackSessions { get; set; } = null!;
    public DbSet<ChatConversation> ChatConversations { get; set; } = null!;
    public DbSet<ChatParticipant> ChatParticipants { get; set; } = null!;
    public DbSet<ChatMessage> ChatMessages { get; set; } = null!;
    public DbSet<WebPushSubscription> WebPushSubscriptions { get; set; } = null!;
    public DbSet<WebPushKeys> WebPushKeys { get; set; } = null!;
    public DbSet<ApnsDevice> ApnsDevices { get; set; } = null!;
    public DbSet<TranscriptionAudioSpend> TranscriptionAudioSpends { get; set; } = null!;
    public DbSet<TrackSyncState> TrackSyncStates { get; set; } = null!;
    public DbSet<UpgradeRequest> UpgradeRequests { get; set; } = null!;
    public DbSet<User> Users { get; set; } = null!;
    public DbSet<Invite> Invites { get; set; } = null!;
    public DbSet<Session> Sessions { get; set; } = null!;
    public DbSet<MagicLinkToken> MagicLinkTokens { get; set; } = null!;
    public DbSet<PairingToken> PairingTokens { get; set; } = null!;
    public DbSet<QuickConnectRequest> QuickConnectRequests { get; set; } = null!;
    public DbSet<WebAuthnCredential> WebAuthnCredentials { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Whether filters apply at all is fixed per model (the cache key says so); whose rows they
        // keep is FilterUserId, read per query.
        var hasUser = _currentUser is not null;

        RowVersions.Map(modelBuilder);

        modelBuilder.Entity<SongMetadata>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.SourcePath }).IsUnique();
            // Owner-scoped active prefix index for folder drill-down and folder enrichment queries (StartsWith / LIKE 'prefix%').
            entity.HasIndex(e => new { e.OwnerUserId, e.SourcePath }, "IX_Songs_OwnerUserId_SourcePath_Active_Prefix")
                .HasOperators(null!, "text_pattern_ops")
                .HasFilter("\"DeletedAtUtc\" IS NULL");
            entity.HasIndex(e => new { e.DeletedAtUtc, e.LastModifiedUtc });
            entity.HasIndex(e => new { e.DeletedAtUtc, e.EnrichmentStatus, e.Id });
            entity.HasIndex(e => new { e.DeletedAtUtc, e.EnrichmentStatus, e.LibraryBuildStatus, e.Id });
            entity.HasIndex(e => new { e.DeletedAtUtc, e.AlbumArtist, e.Album, e.Year, e.Id });
            entity.HasIndex(e => e.DestinationPath).HasOperators("text_pattern_ops");
            entity.HasIndex(e => e.Fingerprint).HasMethod("hash");
            entity.HasIndex(e => new { e.DeletedAtUtc, e.IsDuplicate });
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc });
            // Covers owner-scoped list, album, overview, and stats queries without scanning other tenants or statuses.
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.LibraryBuildStatus });
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.EnrichmentStatus });
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.NormalizedArtistKey });
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.NormalizedAlbumKey, e.NormalizedArtistKey, e.EnrichmentStatus });
            entity.HasIndex(e => e.NormalizedArtistCredits).HasMethod("gin");
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.NormalizedFileName });
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.NormalizedDestinationFileName })
                .HasFilter("\"NormalizedDestinationFileName\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.NormalizedTitleKey });
            entity.HasIndex(e => new { e.OwnerUserId, e.DeletedAtUtc, e.AcquiredAtUtc });
            // Backing fields: EF populates fields directly on materialization so stored derived columns
            // are never clobbered by property-setter ordering, while runtime mutations keep them in sync.
            entity.Property(e => e.Artist).HasField("_artist").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.AlbumArtist).HasField("_albumArtist").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.Album).HasField("_album").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.Artists).HasField("_artists").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.Title).HasField("_title").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.FileName).HasField("_fileName").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.DestinationPath).HasField("_destinationPath").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.PrimitiveCollection(e => e.NormalizedArtistCredits).HasColumnType("text[]");
            entity.Property(e => e.Fingerprint).HasField("_fingerprint").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.PlainLyrics).HasField("_plainLyrics").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.SyncedLyrics).HasField("_syncedLyrics").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.TranscribedSyncedLyrics).HasField("_transcribedSyncedLyrics").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            entity.Property(e => e.TranscribedPlainLyrics).HasField("_transcribedPlainLyrics").UsePropertyAccessMode(PropertyAccessMode.FieldDuringConstruction);
            // "My music" = WHERE OwnerUserId = x AND AcquisitionIntent = Explicit. A full composite,
            // not a partial index on "<> Explicit": the hot query wants the default value, which a
            // filtered index excluding it cannot serve.
            entity.HasIndex(e => new { e.OwnerUserId, e.AcquisitionIntent });
            // Serves SongProvenanceService.DescribeFillsAsync without filtering out soft-deleted seed
            // songs (the index on (OwnerUserId, DeletedAtUtc, NormalizedAlbumKey, ...) leads with DeletedAtUtc).
            entity.HasIndex(e => new { e.OwnerUserId, e.AcquisitionIntent, e.NormalizedAlbumKey });
            // Supports identifier-based lookups / dedupe by ISRC.
            entity.HasIndex(e => e.Isrc);
            // Hosted storage looks for a recording or a file in every library at once, so these do not lead with
            // the owner. The ISRC is compared normalized: its index is on that expression, which only SQL can
            // declare (migration AddCrossLibraryLookupIndexes).
            entity.HasIndex(e => e.SourcePath);
            entity.HasIndex(e => e.PreviousDestinationPath).HasFilter("\"PreviousDestinationPath\" IS NOT NULL");
            entity.HasIndex(e => e.SpotifyId).HasFilter("\"SpotifyId\" IS NOT NULL");
            // Drives the lyrics backfill + re-check sweeps, which scan by lyrics state and take the
            // longest-overdue re-checks first (EnrichmentQueries.WhereReadyForLyricsRecheck).
            entity.HasIndex(e => new { e.DeletedAtUtc, e.LyricsStatus, e.LyricsNextRecheckAfterUtc });
            // History feed timestamp indexes: partial composites so each owner-scoped activity source
            // performs an index scan on its timestamp column instead of scanning the full Songs table.
            entity.HasIndex(e => new { e.OwnerUserId, e.EnrichedAtUtc })
                .HasFilter("\"EnrichedAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.ManuallyApprovedAtUtc })
                .HasFilter("\"ManuallyApprovedAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.LyricsLastAttemptedAtUtc })
                .HasFilter("\"LyricsLastAttemptedAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.LyricsSyncCheckedAtUtc })
                .HasFilter("\"LyricsSyncCheckedAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.TranscribedAtUtc })
                .HasFilter("\"TranscribedAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.LyricsTranslatedAtUtc })
                .HasFilter("\"LyricsTranslatedAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.LibraryBuiltAtUtc })
                .HasFilter("\"LibraryBuiltAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.LibraryBuildLastAttemptedAtUtc })
                .HasFilter("\"LibraryBuildLastAttemptedAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.LikedAtUtc })
                .HasFilter("\"LikedAtUtc\" IS NOT NULL");

            // PipelineSnapshot.ComputeRecentActivityAsync top-K partial indexes: each activity
            // branch performs a bounded index-ordered scan instead of a full-table COALESCE sort.
            entity.HasIndex(e => new { e.OwnerUserId, e.EnrichedAtUtc, e.IndexedAtUtc }, "IX_Songs_Activity_EnrichmentFailed")
                .HasFilter("\"DeletedAtUtc\" IS NULL AND \"EnrichmentStatus\" = 3");
            entity.HasIndex(e => new { e.OwnerUserId, e.LibraryBuildLastAttemptedAtUtc, e.IndexedAtUtc }, "IX_Songs_Activity_BuildFailed")
                .HasFilter("\"DeletedAtUtc\" IS NULL AND \"LibraryBuildStatus\" = 4");
            entity.HasIndex(e => new { e.OwnerUserId, e.EnrichedAtUtc, e.IndexedAtUtc }, "IX_Songs_Activity_NeedsReview")
                .HasFilter("\"DeletedAtUtc\" IS NULL AND \"EnrichmentStatus\" = 2");
            entity.HasIndex(e => new { e.OwnerUserId, e.AcquiredAtUtc }, "IX_Songs_Activity_InLibrary")
                .HasFilter("\"DeletedAtUtc\" IS NULL AND \"DestinationPath\" IS NOT NULL AND \"AcquiredAtUtc\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.IndexedAtUtc }, "IX_Songs_Activity_InLibraryLegacy")
                .HasFilter("\"DeletedAtUtc\" IS NULL AND \"DestinationPath\" IS NOT NULL AND \"AcquiredAtUtc\" IS NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.EnrichedAtUtc }, "IX_Songs_Activity_MatchedUnbuilt")
                .HasFilter("\"DeletedAtUtc\" IS NULL AND \"EnrichmentStatus\" = 1 AND \"DestinationPath\" IS NULL AND \"PreviousDestinationPath\" IS NULL AND \"EnrichedAtUtc\" IS NOT NULL");

            // Idle background-sweep partial indexes: FingerprintBackgroundService polls every 10s
            // and LibraryBuilderBackgroundService polls every 20s; when idle these partial indexes
            // stay empty so each tick reads ~2 index buffers instead of scanning the whole Songs heap.
            entity.HasIndex(e => e.Id, "IX_Songs_PendingFingerprint")
                .HasFilter("\"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\" AND NOT \"HasFingerprint\"");
            entity.HasIndex(e => e.Id, "IX_Songs_PendingBuild")
                .HasFilter($"\"DeletedAtUtc\" IS NULL AND NOT \"IsSynthetic\" AND NOT \"IsDuplicate\" AND (\"LibraryBuildStatus\" <> {(int)LibraryBuildStatus.Done} OR \"PreviousDestinationPath\" IS NOT NULL OR (\"DestinationPath\" IS NULL AND \"AudioAssetId\" IS NULL))");

            entity.HasOne(e => e.DuplicateOf)
                .WithMany()
                .HasForeignKey(e => e.DuplicateOfId)
                .OnDelete(DeleteBehavior.SetNull);

            // Assets are never deleted, so Restrict only guards against a mistake.
            entity.HasOne(e => e.AudioAsset)
                .WithMany()
                .HasForeignKey(e => e.AudioAssetId)
                .OnDelete(DeleteBehavior.Restrict);

            // Global query filter: scope every read to the current user. Background services
            // bypass via .IgnoreQueryFilters().
            entity.HasQueryFilter(s => !hasUser || s.OwnerUserId == FilterUserId);
        });

        // Instance-wide: no owner, no query filter. Songs reach an asset only through their own
        // AudioAssetId, which the songs' filter already scopes.
        modelBuilder.Entity<AudioAsset>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Sha256).HasMaxLength(64);
            entity.HasIndex(e => e.Sha256).IsUnique();
            entity.HasIndex(e => e.StoragePath);
            entity.Property(e => e.Container).HasMaxLength(16);
            entity.Property(e => e.Codec).HasMaxLength(128);
        });

        modelBuilder.Entity<AudioAssetComparison>(entity =>
        {
            entity.HasKey(e => new { e.LowAssetId, e.HighAssetId });
            entity.HasOne<AudioAsset>().WithMany().HasForeignKey(e => e.LowAssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AudioAsset>().WithMany().HasForeignKey(e => e.HighAssetId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SongDuplicateLink>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Pairs are stored in canonical (low, high) order, so this uniquely keys the pair.
            entity.HasIndex(e => new { e.SongIdLow, e.SongIdHigh }).IsUnique();
            entity.HasIndex(e => e.OwnerUserId);
            entity.HasIndex(e => new { e.OwnerUserId, e.Status });
            entity.HasIndex(e => new { e.OwnerUserId, e.DetectedAtUtc });
            entity.HasIndex(e => new { e.OwnerUserId, e.DismissedAtUtc })
                .HasFilter("\"DismissedAtUtc\" IS NOT NULL");

            // A link is meaningless without both songs; songs are soft-deleted in practice, so
            // Cascade only fires on the rare hard delete (e.g. upgrade-merge provisional rows).
            entity.HasOne<SongMetadata>()
                .WithMany()
                .HasForeignKey(e => e.SongIdLow)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<SongMetadata>()
                .WithMany()
                .HasForeignKey(e => e.SongIdHigh)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<ArtistAlias>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.AliasKey }).IsUnique();

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<DedupDismissal>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.Kind, e.ScopeKey, e.KeyLow, e.KeyHigh }).IsUnique();

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<InboxNameSuggestion>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Unique, so a second API process writing the same set (both run for a moment during a
            // deploy) fails its save rather than doubling every suggestion.
            entity.HasIndex(e => new { e.OwnerUserId, e.Kind, e.Position }).IsUnique();
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<InboxNameSuggestionSet>(entity =>
        {
            entity.HasKey(e => e.OwnerUserId);
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SongProviderAttempt>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.SongId, e.Provider }).IsUnique();
            entity.HasIndex(e => new { e.Status, e.RetryAfterUtc });
            entity.HasIndex(e => new { e.AttemptedAtUtc, e.SongId });
            // Status 2 and 4 are NoMatch and Failed, the ones a cooldown brings back.
            entity.HasIndex(e => e.NextRetryAfterUtc)
                .HasFilter("\"Status\" IN (2, 4) AND \"NextRetryAfterUtc\" IS NOT NULL");

            entity.HasOne(e => e.Song)
                .WithMany(s => s.ProviderAttempts)
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            // Mirror Song's tenancy filter so this required dependent is filtered out exactly when
            // its principal would be (otherwise EF warns about the required relationship). Background
            // services that read this DbSet directly bypass via .IgnoreQueryFilters().
            entity.HasQueryFilter(e => !hasUser || e.Song.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SongMusicVideo>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.SongId).IsUnique();
            entity.HasIndex(e => new { e.FetchedAtUtc, e.Status });

            entity.HasOne(e => e.Song)
                .WithOne(s => s.MusicVideo)
                .HasForeignKey<SongMusicVideo>(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            // Mirror Song's tenancy filter (see SongProviderAttempt above).
            entity.HasQueryFilter(e => !hasUser || e.Song.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SongVideoCandidateSet>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.SongId).IsUnique();

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            // Mirror Song's tenancy filter (see SongProviderAttempt above).
            entity.HasQueryFilter(e => !hasUser || e.Song.OwnerUserId == FilterUserId);
        });

        // Canonical album tracklists reconciled across providers. Catalog/reference data shared across
        // users — no OwnerUserId query filter (unlike Songs). The fetch service sweeps by Status.
        modelBuilder.Entity<CanonicalAlbum>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.ArtistKey, e.AlbumKey }).IsUnique();
            entity.HasIndex(e => new { e.Status, e.NextRetryAfterUtc });
            entity.HasIndex(e => new { e.Status, e.ValidationSignature });

            entity.HasMany(e => e.Tracks)
                .WithOne(t => t.CanonicalAlbum)
                .HasForeignKey(t => t.CanonicalAlbumId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CanonicalAlbumTrack>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.CanonicalAlbumId, e.DiscNumber, e.TrackNumber });
            entity.HasIndex(e => e.MusicBrainzRecordingId);
        });

        // External cover fetch cooldowns, keyed by destination album folder. Catalog-style (no
        // per-user filter); the sweep deletes a folder's row once a cover lands on disk.
        modelBuilder.Entity<AlbumCoverFetchAttempt>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.AlbumFolder).IsUnique();
            entity.HasIndex(e => new { e.LastAttemptAtUtc, e.Status });
        });

        // Cached artist portrait lookups, keyed by normalized artist name. Catalog-style (no
        // per-user filter): a portrait is the same for every tenant.
        modelBuilder.Entity<ArtistImage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.NormalizedName).IsUnique();
        });

        // Owner-scoped AI grade of an album's reconciliation (judged against the owner's library).
        modelBuilder.Entity<CanonicalAlbumQualityGrade>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.CanonicalAlbumId, e.GradedAtUtc });
            entity.HasIndex(e => new { e.OwnerUserId, e.GradedAtUtc });
            entity.HasIndex(e => e.Verdict);

            entity.HasOne(e => e.CanonicalAlbum)
                .WithMany()
                .HasForeignKey(e => e.CanonicalAlbumId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        // Owner-scoped album-completion verdict + backfill cursor. Owner-scoped for the same reason
        // CanonicalAlbumQualityGrade is: the verdict depends on which tracks this owner holds.
        modelBuilder.Entity<AlbumCompletionState>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.CanonicalAlbumId }).IsUnique();
            // The sweep picks candidates by "never swept, or due for another look".
            entity.HasIndex(e => new { e.OwnerUserId, e.NextSweepAfterUtc });
            entity.HasIndex(e => new { e.OwnerUserId, e.Status, e.UpdatedAtUtc });

            entity.HasOne(e => e.CanonicalAlbum)
                .WithMany()
                .HasForeignKey(e => e.CanonicalAlbumId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SongMetadataChange>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.SongId, e.CreatedAtUtc });
            // Speeds up batched album-identity-heal lookups in AlbumSplitHealer.
            entity.HasIndex(e => new { e.Source, e.FieldName, e.SongId });
            entity.HasIndex(e => new { e.Source, e.CreatedAtUtc }).HasFilter("\"AppliedAtUtc\" IS NOT NULL");

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            // Mirror Song's tenancy filter so this required dependent is filtered out exactly when
            // its principal would be (otherwise EF warns about the required relationship).
            entity.HasQueryFilter(e => !hasUser || e.Song.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SongQualityGrade>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Latest-grade-per-song lookups and rollups order by GradedAtUtc within a song.
            entity.HasIndex(e => new { e.SongId, e.GradedAtUtc });
            entity.HasIndex(e => new { e.OwnerUserId, e.SongId, e.GradedAtUtc });
            entity.HasIndex(e => new { e.OwnerUserId, e.GradedAtUtc });
            entity.HasIndex(e => e.Verdict);

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            // Mirror Song's tenancy filter so this dependent is filtered exactly when its principal
            // would be. Background services bypass via .IgnoreQueryFilters().
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<CleanEditCheck>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.SongId).IsUnique();
            entity.HasIndex(e => new { e.OwnerUserId, e.Verdict });

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        // The grader trial (Quality/Jev): every arm's answer per subject, kept apart from
        // SongQualityGrades so a shadow answer can never become a subject's current grade.
        modelBuilder.Entity<GraderComparisonRun>(entity =>
        {
            entity.HasKey(e => e.Id);
            // "Has this arm answered this subject on this input?" — the shadow sweep's check.
            entity.HasIndex(e => new { e.SubjectKind, e.SubjectId, e.InputFingerprint, e.Arm, e.Model });
            entity.HasIndex(e => new { e.OwnerUserId, e.CreatedAtUtc });
            entity.Property(e => e.CostUsd).HasPrecision(18, 9);
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<GraderTrialLabel>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.SubjectKind, e.SubjectId, e.InputFingerprint }).IsUnique();
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<DirectoryPreference>(entity =>
        {
            entity.HasKey(e => e.Id);
            // One preference row per (user, folder); looked up by path when toggling and rendering the tree.
            entity.HasIndex(e => new { e.OwnerUserId, e.Path }).IsUnique();

            entity.HasQueryFilter(p => !hasUser || p.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SpotifySettings>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.OwnerUserId).IsUnique();

            if (_secretProtector is not null)
            {
                var protectedString = new ProtectedStringConverter(_secretProtector);
                entity.Property(e => e.ClientSecret).HasConversion(protectedString);
                entity.Property(e => e.AccessToken).HasConversion(protectedString);
                entity.Property(e => e.RefreshToken).HasConversion(protectedString);
            }

            entity.HasQueryFilter(s => !hasUser || s.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<UserScrobbleSettings>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.OwnerUserId).IsUnique();

            if (_secretProtector is not null)
            {
                var protectedString = new ProtectedStringConverter(_secretProtector);
                entity.Property(e => e.LastFmSessionKey).HasConversion(protectedString);
                entity.Property(e => e.ListenBrainzToken).HasConversion(protectedString);
            }

            entity.HasQueryFilter(s => !hasUser || s.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<ScrobbleOutboxItem>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.Status, e.NextAttemptAtUtc });
            entity.HasIndex(e => new { e.UserId, e.Status, e.CreatedAtUtc });
            entity.HasIndex(e => new { e.UserId, e.Provider, e.Status });

            entity.HasQueryFilter(e => !hasUser || e.UserId == FilterUserId);
        });

        // Instance-wide, like RuntimeSettings: no owner, so no query filter.
        modelBuilder.Entity<InstanceSetting>(entity =>
        {
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).HasMaxLength(128);
            entity.Property(e => e.BoundOrigin).HasMaxLength(512);
            if (_secretProtector is not null)
                entity.Property(e => e.SecretValue).HasConversion(new ProtectedStringConverter(_secretProtector));
        });

        // Instance-wide singleton row: yt-dlp's cookies belong to the instance, not to an account.
        modelBuilder.Entity<YouTubeCookieJar>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            if (_secretProtector is not null)
                entity.Property(e => e.Content).HasConversion((ValueConverter)new ProtectedStringConverter(_secretProtector));
        });

        modelBuilder.Entity<SpotifyTrackLibraryMatch>(entity =>
        {
            // Composite PK: one match cache row per (user, spotify track).
            entity.HasKey(e => new { e.OwnerUserId, e.SpotifyTrackId });
            entity.HasIndex(e => e.UpdatedAtUtc);
            entity.HasIndex(e => e.MatchStatus);
            // Speeds up SpotifySaveDates.LoadAsync and LibraryChangeStamp liked-sync scans.
            entity.HasIndex(e => new { e.OwnerUserId, e.Source })
                .HasFilter("\"SpotifyAddedAtUtc\" IS NOT NULL");
            // Speeds up scoped SpotifySaveDates.LoadForSongsAsync lookups by matched song id.
            entity.HasIndex(e => new { e.OwnerUserId, e.MatchedSongId })
                .HasFilter($"\"Source\" = '{SpotifyLibraryComparisonService.SourceLikedSync}' AND \"SpotifyAddedAtUtc\" IS NOT NULL AND \"MatchedSongId\" IS NOT NULL");

            entity.HasQueryFilter(m => !hasUser || m.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SpotifyLikeMirror>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.SongId }).IsUnique();

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<WishlistSource>(entity =>
        {
            entity.HasKey(e => e.Id);
            // One source row per (user, kind, playlist); playlists are keyed by their Spotify id.
            entity.HasIndex(e => new { e.OwnerUserId, e.SourceType, e.SpotifyPlaylistId }).IsUnique();
            // LikedSongs has no playlist id, and nulls never collide in the index above.
            entity.HasIndex(e => e.OwnerUserId, "IX_WishlistSources_OwnerUserId_LikedSongs")
                .IsUnique()
                .HasFilter("\"SourceType\" = 0");
            // Deezer discover playlists are keyed by their Deezer id; the filtered unique index keeps
            // one row per (user, kind, deezer playlist) without colliding with the null-Deezer rows above.
            entity.HasIndex(e => new { e.OwnerUserId, e.SourceType, e.DeezerPlaylistId })
                .IsUnique()
                .HasFilter("\"DeezerPlaylistId\" IS NOT NULL");
            // YouTube playlists likewise, on their own column.
            entity.HasIndex(e => new { e.OwnerUserId, e.SourceType, e.YouTubePlaylistId })
                .IsUnique()
                .HasFilter("\"YouTubePlaylistId\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.SourceType, e.ImportKey })
                .IsUnique()
                .HasFilter("\"ImportKey\" IS NOT NULL");

            entity.HasQueryFilter(s => !hasUser || s.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<FollowedArtist>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.DeezerArtistId }).IsUnique();
            entity.HasIndex(e => new { e.OwnerUserId, e.ArtistKey });
            // The monitor claims whichever follows are due.
            entity.HasIndex(e => e.NextCheckAtUtc);

            entity.HasMany(e => e.Releases)
                .WithOne(r => r.FollowedArtist)
                .HasForeignKey(r => r.FollowedArtistId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<FollowedArtistRelease>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.FollowedArtistId, e.ReleaseKey }).IsUnique();
            entity.HasIndex(e => e.DecidedAtUtc);

            entity.HasQueryFilter(e => !hasUser || e.FollowedArtist.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SongReport>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.CreatedAtUtc });
            entity.HasIndex(e => e.SongId);
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        // Catalog data, like CanonicalAlbum: one row per normalized artist name, not user-scoped.
        modelBuilder.Entity<ArtistCatalogLink>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ArtistKey).IsUnique();
        });

        modelBuilder.Entity<WishlistItem>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Natural cross-source dedupe: one wishlist row per (user, spotify track). Filtered so the
            // many Deezer-sourced rows with a null Spotify id don't collide on the unique constraint.
            entity.HasIndex(e => new { e.OwnerUserId, e.SpotifyTrackId })
                .IsUnique()
                .HasFilter("\"SpotifyTrackId\" IS NOT NULL");
            // Cross-source dedupe by Deezer id (filtered — Spotify-sourced rows have a null Deezer id).
            entity.HasIndex(e => new { e.OwnerUserId, e.DeezerTrackId })
                .IsUnique()
                .HasFilter("\"DeezerTrackId\" IS NOT NULL");
            // And by YouTube video: one row per video, whether a playlist sync or a pasted link added it.
            entity.HasIndex(e => new { e.OwnerUserId, e.YouTubeVideoId })
                .IsUnique()
                .HasFilter("\"YouTubeVideoId\" IS NOT NULL");
            // The download worker sweeps by owner + status, then orders by origin (user-requested work
            // is claimed strictly before album completion), so the index covers all three.
            entity.HasIndex(e => new { e.OwnerUserId, e.Status, e.Origin });
            // AlbumCompletionSweep loads every item it has ever created for an album — any status — to
            // avoid re-queueing a track it already tried.
            entity.HasIndex(e => new { e.OwnerUserId, e.CanonicalAlbumId });
            // Speeds up SpotifySaveDates.LoadAsync and LibraryChangeStamp linked-song scans.
            entity.HasIndex(e => new { e.OwnerUserId, e.DownloadedSongId })
                .HasFilter("\"DownloadedSongId\" IS NOT NULL");
            // The download worker looks for arrived replacements on every pass; there are few or none.
            entity.HasIndex(e => new { e.OwnerUserId, e.ReplacesSongId })
                .HasFilter("\"ReplacesSongId\" IS NOT NULL");
            // The same lookup over every library's requests, with the ISRC in SQL here too.
            entity.HasIndex(e => e.SpotifyTrackId).HasFilter("\"SpotifyTrackId\" IS NOT NULL");
            entity.HasIndex(e => e.DeezerTrackId).HasFilter("\"DeezerTrackId\" IS NOT NULL");
            entity.HasIndex(e => e.DownloadedSourceId).HasFilter("\"DownloadedSourceId\" IS NOT NULL");
            entity.HasIndex(e => new { e.OwnerUserId, e.CreatedAtUtc });
            entity.HasIndex(e => new { e.OwnerUserId, e.UpdatedAtUtc });

            // Removing a source keeps already-acquired tracks (the FK just nulls out).
            entity.HasOne(e => e.WishlistSource)
                .WithMany()
                .HasForeignKey(e => e.WishlistSourceId)
                .OnDelete(DeleteBehavior.SetNull);

            // Dropping a canonical album keeps the items it produced; they just lose their provenance.
            entity.HasOne(e => e.CanonicalAlbum)
                .WithMany()
                .HasForeignKey(e => e.CanonicalAlbumId)
                .OnDelete(DeleteBehavior.SetNull);

            // Songs are soft-deleted in practice; SetNull is defensive against a hard delete.
            entity.HasOne(e => e.DownloadedSong)
                .WithMany()
                .HasForeignKey(e => e.DownloadedSongId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<ExportedPlaylist>(entity =>
        {
            entity.HasKey(e => e.Id);
            // One export row per (user, kind, playlist). Playlists are keyed by their Spotify id, so a
            // rename keeps the same row (and the old .m3u8 is deleted when the computed path changes).
            entity.HasIndex(e => new { e.OwnerUserId, e.Kind, e.SpotifyPlaylistId }).IsUnique();
            // LikedSongs has no playlist id, and nulls never collide in the index above.
            entity.HasIndex(e => e.OwnerUserId, "IX_ExportedPlaylists_OwnerUserId_LikedSongs")
                .IsUnique()
                .HasFilter("\"Kind\" = 0");
            entity.HasIndex(e => new { e.OwnerUserId, e.LastGeneratedAtUtc })
                .HasFilter("\"LastGeneratedAtUtc\" IS NOT NULL");

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<WishlistSourceTrack>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.WishlistSourceId, e.Position });

            // The sync rewrites a source's rows wholesale; they go with the source, and a track goes
            // when its wishlist item is deleted by hand.
            entity.HasOne(e => e.WishlistSource)
                .WithMany()
                .HasForeignKey(e => e.WishlistSourceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WishlistItem)
                .WithMany()
                .HasForeignKey(e => e.WishlistItemId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.WishlistSource.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<Playlist>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.OwnerUserId);
            // One playlist per collected source.
            entity.HasIndex(e => new { e.OwnerUserId, e.WishlistSourceId })
                .IsUnique()
                .HasFilter("\"WishlistSourceId\" IS NOT NULL");

            // Removing a source keeps a playlist that had MusicHoarder additions (as a native one, its
            // synced tracks frozen in by PlaylistService.DetachSourceAsync); the FK only nulls out.
            entity.HasOne(e => e.WishlistSource)
                .WithMany()
                .HasForeignKey(e => e.WishlistSourceId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<PlaylistEntry>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.PlaylistId, e.SongId }).IsUnique();
            entity.HasIndex(e => new { e.PlaylistId, e.Position });

            entity.HasOne(e => e.Playlist)
                .WithMany(p => p.Entries)
                .HasForeignKey(e => e.PlaylistId)
                .OnDelete(DeleteBehavior.Cascade);

            // Crosses tenants for a member's playlist (the song is the grantor's), like UserSongState:
            // the filter is on the playlist's owner, and reads re-check the song through the library scope.
            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.Playlist.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<RuntimeSettings>(entity =>
        {
            entity.HasKey(e => e.Id);
        });

        modelBuilder.Entity<ProviderModuleSetting>(entity =>
        {
            entity.HasKey(e => e.ModuleId);
            entity.Property(e => e.ModuleId).HasMaxLength(128);
        });

        modelBuilder.Entity<IngestRun>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.OwnerUserId, e.StartedAtUtc });
            // The filter is PipelineActivitySource.ReportsAChange: most runs change nothing, and History skips them.
            entity.HasIndex(e => new { e.OwnerUserId, e.StartedAtUtc }, "IX_IngestRuns_ReportsAChange")
                .HasFilter("\"Status\" IN (0, 2, 3) OR \"NewTracks\" > 0 OR \"NewReview\" > 0 OR \"NewFailed\" > 0");

            entity.HasQueryFilter(r => !hasUser || r.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<TrackSyncState>(entity =>
        {
            entity.HasKey(e => e.Id);
            // One outbox row per song; the sweep joins Songs → TrackSyncStates on this.
            entity.HasIndex(e => e.SongId).IsUnique();
            entity.HasIndex(e => new { e.Status, e.NextAttemptAtUtc });
            entity.HasIndex(e => new { e.UpdatedAtUtc, e.Status });

            // The outbox row is meaningless without its song; songs are soft-deleted in practice,
            // so Cascade only fires on the rare hard delete (e.g. upgrade-merge provisional rows).
            entity.HasOne(e => e.Song)
                .WithOne()
                .HasForeignKey<TrackSyncState>(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            // Match the Songs filter (required end) so filtered joins stay consistent.
            entity.HasQueryFilter(e => !hasUser || e.Song!.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<UpgradeRequest>(entity =>
        {
            entity.HasKey(e => e.Id);
            // "Is there an active request for this song?" + the merge sweep's status scan.
            entity.HasIndex(e => new { e.SongId, e.Status });
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => new { e.OwnerUserId, e.CompletedAtUtc })
                .HasFilter("\"CompletedAtUtc\" IS NOT NULL");

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<LibraryWriteEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Primary feed query: owner + date window, newest first.
            entity.HasIndex(e => new { e.OwnerUserId, e.WrittenAtUtc });
            // Per-album/artist filter within the feed.
            entity.HasIndex(e => new { e.OwnerUserId, e.AlbumArtist, e.Album, e.WrittenAtUtc });
            // "Which folders got a cover" and "whose folder is this" (Insights, History). The table is
            // the largest one here and only grows, and both read all of it without this.
            entity.HasIndex(e => new { e.OwnerUserId, e.AlbumFolder, e.Kind });

            // SongId is optional (album-level cover events have none), so keep the events even if a
            // song row is ever hard-deleted (songs are soft-deleted in practice; SetNull is defensive).
            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.SetNull);

            // Filter on OwnerUserId directly (not via e.Song) because the relationship is optional —
            // the stamped owner id is always present even for song-less cover events.
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<EnrichmentSnapshot>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Timeline reads order by capture time within an owner.
            entity.HasIndex(e => new { e.OwnerUserId, e.CapturedAtUtc });

            entity.HasMany(e => e.Songs)
                .WithOne(s => s.Snapshot)
                .HasForeignKey(s => s.SnapshotId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<EnrichmentSnapshotSong>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.SnapshotId, e.SongId });

            // Mirror the parent snapshot's tenancy filter so a child is filtered exactly when its
            // principal would be (otherwise EF warns about the required relationship).
            entity.HasQueryFilter(e => !hasUser || e.Snapshot.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<SongShare>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_SongShares_Target",
                "(\"Scope\" = 2 AND \"PlaylistId\" IS NOT NULL AND \"SongId\" IS NULL) OR (\"Scope\" IN (0, 1) AND \"SongId\" IS NOT NULL AND \"PlaylistId\" IS NULL)"));
            // Public share resolution is a point lookup by token (via IgnoreQueryFilters).
            entity.HasIndex(e => e.Token).IsUnique();
            // The owner's share list sweeps active rows.
            entity.HasIndex(e => new { e.OwnerUserId, e.RevokedAtUtc });
            // Reuse lookup for active playlist shares.
            entity.HasIndex(e => new { e.OwnerUserId, e.PlaylistId });

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Playlist)
                .WithMany()
                .HasForeignKey(e => e.PlaylistId)
                .OnDelete(DeleteBehavior.Cascade);

            // Owner-scoped for the management endpoints; the anonymous share endpoints resolve
            // tokens via .IgnoreQueryFilters() and re-scope by the share's own OwnerUserId.
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<ShareVisit>(entity =>
        {
            entity.HasKey(e => e.Id);
            // The stats reads: one share's rows by kind, and a window of them by time.
            entity.HasIndex(e => new { e.ShareId, e.Kind, e.OccurredAtUtc });
            // The beacon's repeat check: has this visitor done this to this share recently.
            entity.HasIndex(e => new { e.ShareId, e.VisitorKey, e.OccurredAtUtc });

            entity.HasOne(e => e.Share)
                .WithMany()
                .HasForeignKey(e => e.ShareId)
                .OnDelete(DeleteBehavior.Cascade);

            // Owner-scoped like its share (OwnerUserId is copied from it at write time); the
            // anonymous beacons write — and de-duplicate — via .IgnoreQueryFilters().
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        modelBuilder.Entity<TranscriptionAudioSpend>(entity =>
        {
            entity.HasKey(e => e.Id);
            // The meter reads the last day by time, and prunes what is older.
            entity.HasIndex(e => e.AtUtc);
        });

        modelBuilder.Entity<LibraryShareGrant>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Friend-side resolution: "my active grants".
            entity.HasIndex(e => new { e.GranteeUserId, e.RevokedAtUtc });
            // Owner-side management: "what did I share with this friend".
            entity.HasIndex(e => new { e.OwnerUserId, e.GranteeUserId, e.RevokedAtUtc });

            // Both parties see exactly their rows: the owner for management, the grantee for
            // resolution — so the library scope needs no IgnoreQueryFilters() on grants
            // (only on the subsequent Song reads, which are re-scoped to the grant's owner).
            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId || e.GranteeUserId == FilterUserId);
        });

        modelBuilder.Entity<UserSongState>(entity =>
        {
            entity.HasKey(e => e.Id);
            // One state row per (friend, song); the friend-side reads join by these two.
            entity.HasIndex(e => new { e.UserId, e.SongId }).IsUnique();
            // The friend's liked list / recently-played sorts.
            entity.HasIndex(e => new { e.UserId, e.LikedAtUtc });

            entity.HasOne(e => e.Song)
                .WithMany()
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            // Private to the friend it belongs to. The song relationship crosses tenants by
            // design (UserId is the grantee, Song.OwnerUserId the grantor), so the filter is on
            // the state's own UserId — writes additionally verify grant scope at the endpoint.
            entity.HasQueryFilter(e => !hasUser || e.UserId == FilterUserId);
        });

        // Append-only play history, private to the listener like UserSongState. SongId is a plain
        // number (no FK) so history outlives whatever happens to the song.
        modelBuilder.Entity<ListeningEvent>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Title).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.Artist).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.AlbumArtist).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.Album).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.Genre).HasMaxLength(SongTags.MaxTextLength);
            entity.HasIndex(e => new { e.UserId, e.PlayedAtUtc });
            entity.HasQueryFilter(e => !hasUser || e.UserId == FilterUserId);
        });

        modelBuilder.Entity<SongSkip>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Title).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.Artist).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.AlbumArtist).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.Album).HasMaxLength(SongTags.MaxTextLength);
            entity.Property(e => e.Genre).HasMaxLength(SongTags.MaxTextLength);
            entity.HasIndex(e => new { e.UserId, e.SkippedAtUtc });
            entity.HasIndex(e => new { e.UserId, e.ClientId }).IsUnique();
            entity.HasQueryFilter(e => !hasUser || e.UserId == FilterUserId);
        });

        // The account's remembered playback session: one row per user, private to that user like
        // the other per-user tables. PlaybackCoordinator reads and writes it with
        // IgnoreQueryFilters() and an explicit OwnerUserId, because it runs outside any request.
        modelBuilder.Entity<PlaybackSession>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.OwnerUserId).IsUnique();

            entity.HasQueryFilter(e => !hasUser || e.OwnerUserId == FilterUserId);
        });

        // Chat. A message is visible to the accounts taking part in its conversation, unless it was
        // addressed to one of them only (a share-link open is shown to the person who opened it,
        // never to the link's owner). ChatService scopes every read explicitly — the conversations
        // you take part in, the messages you may see — and the message filter is the backstop for
        // the content itself. Conversations and participants carry none: a conversation must be
        // able to name its other members, and a filter on the conversation alone would make it the
        // filtered required end of its participants (the one fix for that, a participant filter,
        // would have to reference participants inside itself, which EF cannot guard against
        // looping). Push delivery runs outside any request and reads with IgnoreQueryFilters().
        modelBuilder.Entity<ChatConversation>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.DirectKey).IsUnique();
            entity.HasIndex(e => e.LastMessageAtUtc);
        });

        modelBuilder.Entity<ChatParticipant>(entity =>
        {
            entity.HasKey(e => new { e.ConversationId, e.UserId });
            // "My conversations".
            entity.HasIndex(e => e.UserId);

            entity.HasOne(e => e.Conversation)
                .WithMany(c => c.Participants)
                .HasForeignKey(e => e.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            // A conversation's messages, newest first, and the unread counts after a timestamp.
            entity.HasIndex(e => new { e.ConversationId, e.CreatedAtUtc });
            // "Has this share already been put in this person's chats?"
            entity.HasIndex(e => new { e.ShareId, e.VisibleToUserId });

            entity.HasOne(e => e.Conversation)
                .WithMany(c => c.Messages)
                .HasForeignKey(e => e.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne<ChatMessage>()
                .WithMany()
                .HasForeignKey(e => e.ReplyToMessageId)
                .OnDelete(DeleteBehavior.SetNull);

            // Shares are revoked, never deleted; SetNull only guards the FK.
            entity.HasOne(e => e.Share)
                .WithMany()
                .HasForeignKey(e => e.ShareId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasQueryFilter(e => !hasUser
                || ((e.VisibleToUserId == null || e.VisibleToUserId == FilterUserId)
                    && e.Conversation!.Participants.Any(p => p.UserId == FilterUserId)));
        });

        modelBuilder.Entity<WebPushSubscription>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Endpoint }).IsUnique();

            entity.HasQueryFilter(e => !hasUser || e.UserId == FilterUserId);
        });

        modelBuilder.Entity<ApnsDevice>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Token }).IsUnique();

            entity.HasQueryFilter(e => !hasUser || e.UserId == FilterUserId);
        });

        modelBuilder.Entity<WebPushKeys>(entity =>
        {
            entity.HasKey(e => e.Id);
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.EmailNormalized).IsUnique();

            // Stored as the raw [Flags] int. The seeded rows below get 0 and rely on
            // CurrentUser.Effective granting an Admin everything, so no seed data churns when a
            // capability is added.
            entity.Property(e => e.Capabilities)
                .HasConversion<int>()
                .HasDefaultValue(Capability.None);

            // Guard concurrent first-run setup writes across processes (UPDATE ... WHERE PasswordHash IS NULL).
            entity.Property(e => e.PasswordHash).IsConcurrencyToken();

            entity.HasData(
                new User
                {
                    Id = WellKnownUsers.OwnerId,
                    Email = WellKnownUsers.OwnerPlaceholderEmail,
                    EmailNormalized = User.Normalize(WellKnownUsers.OwnerPlaceholderEmail),
                    DisplayName = "Owner",
                    Role = UserRole.Admin,
                    IsDisabled = false,
                    CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                },
                new User
                {
                    Id = WellKnownUsers.DemoId,
                    Email = WellKnownUsers.DemoPlaceholderEmail,
                    EmailNormalized = User.Normalize(WellKnownUsers.DemoPlaceholderEmail),
                    DisplayName = "Demo",
                    Role = UserRole.Demo,
                    IsDisabled = false,
                    CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                });
        });

        modelBuilder.Entity<Session>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.UserId);
            entity.HasIndex(e => e.ExpiresAtUtc);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MagicLinkToken>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => new { e.UserId, e.ConsumedAtUtc, e.ExpiresAtUtc });
            entity.Property(e => e.ConsumedAtUtc).IsConcurrencyToken();

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PairingToken>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => new { e.UserId, e.ConsumedAtUtc, e.ExpiresAtUtc });
            entity.Property(e => e.ConsumedAtUtc).IsConcurrencyToken();

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<QuickConnectRequest>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.CodeHash).IsUnique();
            entity.HasIndex(e => e.SecretHash).IsUnique();
            entity.HasIndex(e => new { e.Status, e.ExpiresAtUtc });
            entity.Property(e => e.ConsumedAtUtc).IsConcurrencyToken();

            entity.HasOne(e => e.ApprovedByUser)
                .WithMany()
                .HasForeignKey(e => e.ApprovedByUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Invite>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Anonymous acceptance is a point lookup by hash (via IgnoreQueryFilters — the
            // clicker may carry a stale demo/friend cookie whose filter would hide the row).
            entity.HasIndex(e => e.TokenHash).IsUnique();
            // The owner's pending-invites list sweeps active rows.
            entity.HasIndex(e => new { e.CreatedByUserId, e.RevokedAtUtc });
            // Create-or-rotate looks up by the invited email.
            entity.HasIndex(e => e.EmailNormalized);
            entity.Property(e => e.ConsumedAtUtc).IsConcurrencyToken();
            entity.Property(e => e.RevokedAtUtc).IsConcurrencyToken();

            // Owner-scoped for the management endpoints, same posture as SongShare.
            entity.HasQueryFilter(e => !hasUser || e.CreatedByUserId == FilterUserId);
        });

        modelBuilder.Entity<WebAuthnCredential>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Looked up by the authenticator-issued id during assertion; unique across all users.
            entity.HasIndex(e => e.CredentialId).IsUnique();
            entity.HasIndex(e => e.UserId);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
