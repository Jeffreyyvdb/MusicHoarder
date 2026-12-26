using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Persistence;

/// <summary>
/// LRCLIB is community-contributed and keeps growing, so a song's lyrics outcome is re-checked on a
/// backoff. These cover the two rules that make that safe: a re-check may only ever *improve* the
/// stored lyrics, and a resolved song must drop out of the schedule entirely.
/// </summary>
public class SongMetadataLyricsRecheckTests
{
    private static readonly DateTime Now = new(2026, 8, 3, 12, 0, 0, DateTimeKind.Utc);

    private static SongMetadata NewSong() => new()
    {
        SourcePath = "/src/a.flac",
        FileName = "a.flac",
        Extension = ".flac",
        FileSizeBytes = 1234L,
        LastModifiedUtc = Now,
        IndexedAtUtc = Now,
        Artist = "Artist",
        Title = "Title",
        EnrichmentStatus = EnrichmentStatus.Matched,
    };

    private static SongMetadata NotFoundSong()
    {
        var song = NewSong();
        song.MarkLyricsNotFound();
        return song;
    }

    private static SongMetadata PlainOnlySong()
    {
        var song = NewSong();
        song.ApplyLyricsResult(null, "a line", instrumental: false);
        return song;
    }

    // --- Candidacy ---

    [Fact]
    public void NotFoundAndFailedAndPlainOnly_AreRecheckCandidates()
    {
        Assert.True(NotFoundSong().IsLyricsRecheckCandidate);
        Assert.True(PlainOnlySong().IsLyricsRecheckCandidate);

        var failed = NewSong();
        failed.MarkLyricsFailed();
        Assert.True(failed.IsLyricsRecheckCandidate);
    }

    [Fact]
    public void SyncedAndInstrumentalAndNotFetched_AreNotRecheckCandidates()
    {
        var synced = NewSong();
        synced.ApplyLyricsResult("[00:01.00]a line", "a line", instrumental: false);
        Assert.False(synced.IsLyricsRecheckCandidate);

        var instrumental = NewSong();
        instrumental.ApplyLyricsResult(null, null, instrumental: true);
        Assert.False(instrumental.IsLyricsRecheckCandidate);

        // Owned by the backfill sweep, which fetches immediately rather than after a cooldown.
        Assert.False(NewSong().IsLyricsRecheckCandidate);
    }

    [Fact]
    public void UnmatchedOrUnnamedSongs_AreNotRecheckCandidates()
    {
        var pending = NotFoundSong();
        pending.EnrichmentStatus = EnrichmentStatus.Pending;
        Assert.False(pending.IsLyricsRecheckCandidate);

        var unnamed = NotFoundSong();
        unnamed.Title = null;
        Assert.False(unnamed.IsLyricsRecheckCandidate);
    }

    // --- Upgrade-only application ---

    [Fact]
    public void Upgrade_AppliesSyncedLyricsOverPlainOnly()
    {
        var song = PlainOnlySong();

        Assert.True(song.TryApplyLyricsUpgrade("[00:01.00]a line", "a line", instrumental: false, lrclibId: 42));

        Assert.Equal("[00:01.00]a line", song.SyncedLyrics);
        Assert.Equal(LyricsStatus.Fetched, song.LyricsStatus);
        Assert.Equal("42", song.LrclibId);
        // Now terminal — nothing better for LRCLIB to give.
        Assert.False(song.IsLyricsRecheckCandidate);
    }

    [Fact]
    public void Upgrade_KeepsExistingPlainLyricsWhenResponseCarriesOnlySynced()
    {
        var song = PlainOnlySong();

        Assert.True(song.TryApplyLyricsUpgrade("[00:01.00]a line", null, instrumental: false));

        Assert.Equal("a line", song.PlainLyrics);
    }

    [Fact]
    public void Upgrade_AppliesFirstLyricsToANotFoundSong()
    {
        var song = NotFoundSong();

        Assert.True(song.TryApplyLyricsUpgrade(null, "a line", instrumental: false));

        Assert.Equal("a line", song.PlainLyrics);
        Assert.Equal(LyricsStatus.Fetched, song.LyricsStatus);
        // Still improvable: an LRC may show up later.
        Assert.True(song.IsLyricsRecheckCandidate);
    }

    [Fact]
    public void Upgrade_NeverClearsLyricsOnAnInstrumentalVerdict()
    {
        var song = PlainOnlySong();

        Assert.False(song.TryApplyLyricsUpgrade(null, null, instrumental: true));

        Assert.Equal("a line", song.PlainLyrics);
        Assert.Equal(LyricsStatus.Fetched, song.LyricsStatus);
    }

    [Fact]
    public void Upgrade_AcceptsAnInstrumentalVerdictWhenNoLyricsAreStored()
    {
        var song = NotFoundSong();

        Assert.True(song.TryApplyLyricsUpgrade(null, null, instrumental: true));

        Assert.Equal(LyricsStatus.Instrumental, song.LyricsStatus);
        Assert.False(song.IsLyricsRecheckCandidate);
    }

    // --- Backoff ---

    [Fact]
    public void RecordAttempt_SchedulesAnExponentiallyGrowingRecheck()
    {
        var song = NotFoundSong();

        song.RecordLyricsAttempt(Now, baseCooldownDays: 7, maxCooldownDays: 90);
        Assert.Equal(1, song.LyricsFetchAttempts);
        Assert.Equal(Now, song.LyricsLastAttemptedAtUtc);
        Assert.Equal(Now.AddDays(7), song.LyricsNextRecheckAfterUtc);

        song.RecordLyricsAttempt(Now, baseCooldownDays: 7, maxCooldownDays: 90);
        Assert.Equal(Now.AddDays(14), song.LyricsNextRecheckAfterUtc);

        song.RecordLyricsAttempt(Now, baseCooldownDays: 7, maxCooldownDays: 90);
        Assert.Equal(Now.AddDays(28), song.LyricsNextRecheckAfterUtc);
    }

    [Theory]
    [InlineData(1, 7)]
    [InlineData(4, 56)]
    [InlineData(5, 90)]      // capped
    [InlineData(400, 90)]    // exponent clamped, no overflow
    public void ComputeRecheckDelay_IsCappedAndOverflowSafe(int attempts, int expectedDays)
    {
        Assert.Equal(expectedDays, SongMetadata.ComputeLyricsRecheckDelayDays(attempts, 7, 90));
    }

    [Fact]
    public void RecordAttempt_ClearsTheScheduleOnceTheOutcomeIsTerminal()
    {
        var song = NotFoundSong();
        song.RecordLyricsAttempt(Now, 7, 90);
        Assert.NotNull(song.LyricsNextRecheckAfterUtc);

        song.TryApplyLyricsUpgrade("[00:01.00]a line", "a line", instrumental: false);
        song.RecordLyricsAttempt(Now, 7, 90);

        Assert.Null(song.LyricsNextRecheckAfterUtc);
    }

    [Fact]
    public void ResetLyrics_ClearsTheRecheckBookkeeping()
    {
        var song = NotFoundSong();
        song.RecordLyricsAttempt(Now, 7, 90);

        song.ResetLyrics();

        Assert.Equal(0, song.LyricsFetchAttempts);
        Assert.Null(song.LyricsLastAttemptedAtUtc);
        Assert.Null(song.LyricsNextRecheckAfterUtc);
        Assert.Equal(LyricsStatus.NotFetched, song.LyricsStatus);
    }

    [Fact]
    public void A_correction_to_the_same_lrclib_entry_replaces_the_words_and_marks_them_changed()
    {
        var song = NewSong();
        song.ApplyLyricsResult(null, "a line", instrumental: false, lrclibId: 7);
        var before = song.LyricsTextChangedAtUtc;

        Assert.True(song.TryApplyLyricsUpgrade(null, "a corrected line", instrumental: false, lrclibId: 7));

        Assert.Equal("a corrected line", song.PlainLyrics);
        Assert.NotEqual(before, song.LyricsTextChangedAtUtc);
    }

    [Fact]
    public void A_different_lrclib_entry_does_not_replace_the_words()
    {
        var song = NewSong();
        song.ApplyLyricsResult(null, "a line", instrumental: false, lrclibId: 7);

        Assert.False(song.TryApplyLyricsUpgrade(null, "another song's line", instrumental: false, lrclibId: 8));
        Assert.Equal("a line", song.PlainLyrics);
    }

    [Fact]
    public void Every_writer_of_the_official_words_marks_when_they_changed()
    {
        var song = NewSong();
        song.SetOfficialLyricsText(null, "a line");
        var first = song.LyricsTextChangedAtUtc;
        Assert.NotNull(first);

        song.SetOfficialLyricsText(null, "a line");
        Assert.Equal(first, song.LyricsTextChangedAtUtc);

        song.SetOfficialLyricsText("[00:01.00]a line", "a line");
        Assert.NotEqual(first, song.LyricsTextChangedAtUtc);
    }

    [Fact]
    public void Lrclibs_instrumental_verdict_hides_an_earlier_transcript_without_deleting_it()
    {
        var song = NotFoundSong();
        song.ApplyTranscriptionResult("[00:01.00]words the ai heard", "words the ai heard", "whisper-test");
        song.PreferredLyricsSource = PreferredLyricsSource.Transcribed;

        Assert.True(song.TryApplyLyricsUpgrade(null, null, instrumental: true));

        Assert.Null(song.DisplaySyncedLyrics);
        Assert.Null(song.EffectiveSyncedLyrics);
        Assert.True(song.ShowsAsInstrumental);
        Assert.Equal("[00:01.00]words the ai heard", song.TranscribedSyncedLyrics);
    }

    [Fact]
    public void New_official_words_replace_an_ai_version_that_timed_the_old_ones()
    {
        var song = PlainOnlySong();
        song.ApplyTranscriptionResult("[00:01.00]a line", "a line", "whisper-test", alignedToReference: true);
        song.PreferredLyricsSource = PreferredLyricsSource.Transcribed;

        Assert.True(song.TryApplyLyricsUpgrade("[00:02.00]a corrected line", "a corrected line", instrumental: false));

        Assert.Equal("[00:02.00]a corrected line", song.DisplaySyncedLyrics);
        Assert.Equal("[00:02.00]a corrected line", song.EffectiveSyncedLyrics);
    }

    [Fact]
    public void An_ai_version_the_owner_chose_over_unaligned_words_stays_chosen()
    {
        var song = PlainOnlySong();
        song.ApplyTranscriptionResult("[00:01.00]what the ai heard", "what the ai heard", "whisper-test");
        song.PreferredLyricsSource = PreferredLyricsSource.Transcribed;

        song.SetOfficialLyricsText(null, "a corrected line");

        Assert.Equal(PreferredLyricsSource.Transcribed, song.PreferredLyricsSource);
    }

    // --- Manual lyrics ---

    [Theory]
    [InlineData(null, "my line")]
    [InlineData("[00:01.00]my line", null)]
    [InlineData(null, null)]
    public void What_the_owner_wrote_or_cleared_is_never_replaced_by_a_lookup(string? synced, string? plain)
    {
        var song = NewSong();
        song.ApplyLyricsResult(null, "a line", instrumental: false, lrclibId: 7);

        song.ApplyManualLyrics(synced, plain, instrumental: false);

        Assert.False(song.IsLyricsRecheckCandidate);
        Assert.Null(song.LrclibId);
        Assert.False(song.TryApplyLyricsUpgrade(null, "a line, corrected", instrumental: false, lrclibId: 7));
        Assert.False(song.TryApplyLyricsUpgrade("[00:01.00]a line", "a line", instrumental: false, lrclibId: 8));
        Assert.Equal(synced, song.SyncedLyrics);
        Assert.Equal(plain, song.PlainLyrics);
        Assert.Equal(LyricsOrigin.Manual, song.LyricsOrigin);
    }

    [Fact]
    public void Resetting_lyrics_hands_a_manual_song_back_to_the_lookups()
    {
        var song = NewSong();
        song.ApplyManualLyrics(null, "my line", instrumental: false);

        song.ResetLyrics();

        Assert.Equal(LyricsOrigin.Lrclib, song.LyricsOrigin);
        Assert.True(song.TryApplyLyricsUpgrade(null, "a line", instrumental: false, lrclibId: 7));
    }
}
