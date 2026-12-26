using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.BackgroundWork;

namespace MusicHoarder.Api.Tests.Invariants;

public class DerivedRuleInvariantTests
{
    private static readonly string ApiRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../MusicHoarder.Api"));

    [Fact]
    public void Claim_order_is_total_over_every_origin_and_puts_asks_before_follows_before_album_completion()
    {
        var origins = Enum.GetValues<WishlistItemOrigin>();
        Assert.Equal(
            [WishlistItemOrigin.UserRequested, WishlistItemOrigin.AlbumCompletion, WishlistItemOrigin.ArtistRequest, WishlistItemOrigin.ArtistMonitor],
            origins);

        var rankOrder = WishlistItemOrigins.ClaimOrder.Compile();
        var rank = origins.ToDictionary(o => o, o => rankOrder(new WishlistItem { Origin = o }));
        Assert.Equal(rank[WishlistItemOrigin.UserRequested], rank[WishlistItemOrigin.ArtistRequest]);
        Assert.True(rank[WishlistItemOrigin.ArtistRequest] < rank[WishlistItemOrigin.ArtistMonitor]);
        Assert.True(rank[WishlistItemOrigin.ArtistMonitor] < rank[WishlistItemOrigin.AlbumCompletion]);

        using var db = new MusicHoarderDbContext(new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        foreach (var origin in origins.Reverse())
            db.WishlistItems.Add(new WishlistItem { Origin = origin, Title = origin.ToString(), Artist = "a" });
        db.SaveChanges();
        var translated = db.WishlistItems.AsNoTracking().OrderBy(WishlistItemOrigins.ClaimOrder).ThenBy(w => w.Origin)
            .Select(w => w.Origin).ToList();
        var compiled = origins.OrderBy(o => rank[o]).ThenBy(o => o).ToList();
        var byNumber = origins.OrderBy(o => o).ToList();

        Assert.Equal(compiled, translated);
        Assert.NotEqual(byNumber, translated);
    }

    [Fact]
    public void No_query_orders_wishlist_items_by_the_stored_origin_number()
    {
        var offenders = new List<string>();
        var pattern = new Regex(@"(OrderBy|ThenBy)(Descending)?\(\s*\w+\s*=>\s*\w+\.Origin\s*\)");
        foreach (var file in Directory.EnumerateFiles(ApiRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains("/bin/", StringComparison.Ordinal) || file.Contains("/obj/", StringComparison.Ordinal))
                continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                if (pattern.IsMatch(lines[i]) && !lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal))
                    offenders.Add($"{Path.GetRelativePath(ApiRoot, file)}:{i + 1}: {lines[i].Trim()}");
        }

        Assert.True(offenders.Count == 0, "OrderBy(w => w.Origin) puts follows after album completion:\n" + string.Join("\n", offenders));
    }

    private static LyricsFacts FactsAsTheInsightReadsThem(SongMetadata s) => new(
        s.LyricsStatus, s.LyricsOrigin, s.IsInstrumental,
        s.SyncedLyrics != null && s.SyncedLyrics != "",
        s.PlainLyrics != null && s.PlainLyrics != "",
        s.TranscribedSyncedLyrics != null && s.TranscribedSyncedLyrics != "",
        s.TranscribedPlainLyrics != null && s.TranscribedPlainLyrics != "",
        s.PreferredLyricsSource, s.TranscriptionStatus, s.TranscriptionAlignedToReference,
        s.LyricsSyncOffsetMs != null,
        !string.IsNullOrWhiteSpace(s.Title) && !string.IsNullOrWhiteSpace(s.Artist));

    private static IEnumerable<string> Disagreements(SongMetadata song)
    {
        var outcome = LyricsOutcomes.Classify(FactsAsTheInsightReadsThem(song));
        if (!LyricsOutcomes.Segments.Any(s => s.Key == outcome.Key))
            yield return $"unknown segment {outcome.Key}";
        if (outcome.ShowsSyncedLyrics != !string.IsNullOrWhiteSpace(song.DisplaySyncedLyrics))
            yield return $"{outcome.Key}: ShowsSyncedLyrics {outcome.ShowsSyncedLyrics} but the entity displays synced '{song.DisplaySyncedLyrics}'";
        var instrumental = LyricsOutcomes.NeedsNoWords(outcome.Key);
        if (instrumental != song.ShowsAsInstrumental)
            yield return $"{outcome.Key}: instrumental segment {instrumental} but the entity says ShowsAsInstrumental {song.ShowsAsInstrumental}";
        var ai = outcome.Key is LyricsOutcomes.AiTimedOfficial or LyricsOutcomes.AiWritten;
        if (outcome.ShowsSyncedLyrics && ai != (song.LyricsProvenance != LyricsProvenance.Human))
            yield return $"{outcome.Key}: AI segment {ai} but provenance {song.LyricsProvenance}";
    }

    private static IEnumerable<SongMetadata> LyricSongs(string?[] texts)
    {
        foreach (var status in Enum.GetValues<LyricsStatus>())
            foreach (var origin in Enum.GetValues<LyricsOrigin>())
                foreach (var synced in texts)
                    foreach (var plain in texts)
                        foreach (var tSynced in texts)
                            foreach (var tPlain in texts)
                                foreach (var preferred in Enum.GetValues<PreferredLyricsSource>())
                                    foreach (var instrumental in new bool?[] { null, false, true })
                                        foreach (var aligned in new[] { false, true })
                                            foreach (var offset in new int?[] { null, 400 })
                                                foreach (var transcription in Enum.GetValues<TranscriptionStatus>())
                                                    foreach (var named in new[] { true, false })
                                                        if (status != LyricsStatus.Instrumental || (synced is null && plain is null))
                                                            yield return BackgroundWorkTestData.NewSong(1, s =>
                                                            {
                                                                s.LyricsStatus = status; s.LyricsOrigin = origin; s.IsInstrumental = instrumental;
                                                                s.SyncedLyrics = synced; s.PlainLyrics = plain;
                                                                s.TranscribedSyncedLyrics = tSynced; s.TranscribedPlainLyrics = tPlain;
                                                                s.PreferredLyricsSource = preferred; s.TranscriptionStatus = transcription;
                                                                s.TranscriptionAlignedToReference = aligned; s.LyricsSyncOffsetMs = offset;
                                                                if (!named) s.Title = "";
                                                            });
    }

    /// <summary>
    /// Every combination of the entity columns the classifier reads, every lyric text null or words,
    /// with the facts built exactly as LyricsInsight's SQL builds them — including LyricsStatus
    /// Instrumental and an unsearchable row, which the existing combination test leaves out. An
    /// Instrumental row holds no official text (ApplyLyricsResult clears it; the lyrics machine in
    /// SongStateMachineInvariantTests finds the one writer that breaks that, ApplyLyricsSyncOffset).
    /// </summary>
    [Fact]
    public void The_lyrics_breakdown_agrees_with_the_entity_for_every_stored_combination()
    {
        var disagreements = new List<string>();
        var count = 0;
        foreach (var song in LyricSongs([null, "[00:01.00] w"]))
        {
            count++;
            disagreements.AddRange(Disagreements(song));
        }

        Assert.True(count > 9000, $"{count} combinations");
        Assert.Equal(39_168, count);
        Assert.True(disagreements.Count == 0, $"{disagreements.Count} disagreements:\n" + string.Join("\n", disagreements.Distinct().Take(20)));
    }

    [Fact(Skip = "counterexample: a whitespace-only lyric column counts as text in LyricsInsight's SQL but as blank in the entity; every entity writer normalizes blanks to null (see the pinned test and the lyrics machine)")]
    public void The_lyrics_breakdown_agrees_with_the_entity_when_a_column_holds_only_whitespace()
    {
        var disagreements = LyricSongs([null, "  ", "[00:01.00] w"]).SelectMany(Disagreements).ToList();
        Assert.True(disagreements.Count == 0, string.Join("\n", disagreements.Distinct().Take(20)));
    }

    [Fact]
    public async Task A_whitespace_only_synced_lyric_is_counted_as_synced_by_the_insight_but_shown_as_nothing()
    {
        using var h = new BackgroundWorkHarness();
        SongMetadata? row = null;
        h.Seed(db => db.Songs.Add(row = BackgroundWorkTestData.NewSong(1, s =>
        {
            s.LyricsStatus = LyricsStatus.Fetched;
            s.SyncedLyrics = "   ";
        })));

        var detail = await h.DescribeAsync(BackgroundJobIds.Lyrics);
        var breakdown = detail.Panel<BreakdownPanelDto>("Where every song's lyrics come from");

        Assert.Equal(1, breakdown.Segments.Single(s => s.Key == LyricsOutcomes.LrclibSynced).Count);
        Assert.True(string.IsNullOrWhiteSpace(row!.DisplaySyncedLyrics));

        var normalized = BackgroundWorkTestData.NewSong(2);
        normalized.ApplyLyricsResult("   ", null, instrumental: false);
        Assert.Null(normalized.SyncedLyrics);
    }

    private sealed record StampInput(int Id, DateTime Modified, DateTime? Built, bool Art, string? Dest, string? Source, DateTime? Cover);

    private static string Stamp(StampInput i) =>
        CoverVersionStamp.ForSong(i.Id, i.Modified, i.Built, i.Art, i.Dest, i.Source, i.Cover);

    /// <summary>
    /// Each of the seven columns over three values ({unset, a, b}; 2 for the bool) with every other
    /// column over the same values: changing any one column always moves the stamp. 3^6 x 2 rows,
    /// every single-column neighbour of each.
    /// </summary>
    [Fact]
    public void Changing_any_one_cover_column_moves_the_version()
    {
        var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddTicks(1);
        int[] ids = [1, 2, 3];
        DateTime[] modified = [t1, t2, t2.AddDays(1)];
        DateTime?[] stamps = [null, t1, t2];
        string?[] paths = [null, "/m/a.flac", "/m/b.flac"];
        var rows =
            from id in ids
            from m in modified
            from b in stamps
            from art in new[] { false, true }
            from d in paths
            from s in paths
            from c in stamps
            select new StampInput(id, m, b, art, d, s, c);
        var violations = new List<string>();
        var count = 0;
        foreach (var row in rows)
        {
            var stamp = Stamp(row);
            StampInput[] neighbours =
            [
                .. ids.Where(v => v != row.Id).Select(v => row with { Id = v }),
                .. modified.Where(v => v != row.Modified).Select(v => row with { Modified = v }),
                .. stamps.Where(v => v != row.Built).Select(v => row with { Built = v }),
                row with { Art = !row.Art },
                .. paths.Where(v => v != row.Dest).Select(v => row with { Dest = v }),
                .. paths.Where(v => v != row.Source).Select(v => row with { Source = v }),
                .. stamps.Where(v => v != row.Cover).Select(v => row with { Cover = v }),
            ];
            foreach (var n in neighbours)
            {
                count++;
                if (Stamp(n) == stamp)
                    violations.Add($"{row} and {n} share {stamp}");
            }
        }

        Assert.True(count > 10_000, $"{count} pairs");
        Assert.True(violations.Count == 0, string.Join("\n", violations.Take(10)));
    }

    [Fact]
    public void Two_paths_that_trade_a_separator_share_a_version()
    {
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var a = CoverVersionStamp.ForSong(1, t, t, true, "/d/x|y", "/s/z", null);
        var b = CoverVersionStamp.ForSong(1, t, t, true, "/d/x", "y|/s/z", null);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Every_destination_cover_write_moves_the_cover_version()
    {
        var call = new Regex(@"\b\w*[cC]overWriter\.(WriteIfMissing\w*|ReplaceWithSpotify\w*)\(");
        var sites = new List<string>();
        var unflagged = new List<string>();
        foreach (var file in Directory.EnumerateFiles(ApiRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains("/bin/", StringComparison.Ordinal) || file.Contains("/obj/", StringComparison.Ordinal))
                continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!call.IsMatch(lines[i]))
                    continue;
                var site = $"{Path.GetRelativePath(ApiRoot, file)}:{i + 1}";
                sites.Add(site);
                var window = string.Join("\n", lines[i..Math.Min(lines.Length, i + 40)]);
                if (!window.Contains("DestinationCoverFlagger.FlagFolderAsync(", StringComparison.Ordinal))
                    unflagged.Add(site);
            }
        }

        Assert.Equal(3, sites.Count);
        Assert.True(unflagged.Count == 0, "cover writes not followed by FlagFolderAsync:\n" + string.Join("\n", unflagged));
    }
}
