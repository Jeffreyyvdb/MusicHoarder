using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Providers;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Spotify;

public class SpotifyLikeMirrorReconcilerTests
{
    private const string Account = "me";
    private static readonly Guid Owner = WellKnownUsers.OwnerId;

    private static string TrackId(int n) => n.ToString("D22");

    // ── Saving ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_like_not_yet_on_spotify_is_saved_and_recorded()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Equal([TrackId(1)], h.Spotify.Saved.ToList());
        var row = await h.MirrorAsync(1);
        Assert.True(row.LastSyncedLiked);
        Assert.Equal(Account, row.SpotifyAccountId);
        Assert.Equal(TrackId(1), row.SpotifyTrackId);
    }

    [Fact]
    public async Task A_track_already_in_liked_songs_is_not_saved_again_but_is_recorded()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_track_removed_on_spotify_while_still_liked_here_is_not_saved_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task Unliking_here_removes_the_track_from_spotify()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(TrackId(1), h.Spotify.Saved);
        Assert.False((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task Liking_again_after_an_unlike_saves_the_track_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: false, trackId: TrackId(1));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task Another_spotify_account_makes_the_base_unknown_so_likes_are_evaluated_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddSong(2, liked: false, spotifyId: TrackId(2));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1), account: "old");
        h.AddMirror(2, baseLiked: true, trackId: TrackId(2), account: "old");
        h.Spotify.Saved.Add(TrackId(2));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
        Assert.Equal(Account, (await h.MirrorAsync(1)).SpotifyAccountId);
        // The unlike was agreed with the old account, so it says nothing about the new one.
        Assert.Contains(TrackId(2), h.Spotify.Saved);
        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "remove");
    }

    [Fact]
    public async Task Another_song_standing_for_the_same_track_keeps_it_saved()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddSong(2, liked: true, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.AddMirror(2, baseLiked: true, trackId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
    }

    // ── Whose songs ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Member_and_demo_likes_never_reach_spotify()
    {
        var h = new Harness();
        var member = TestUsers.FriendId;
        h.AddSong(1, liked: true, spotifyId: TrackId(1), owner: member);
        h.AddSong(2, liked: true, spotifyId: TrackId(2), owner: TestUsers.DemoId);
        h.AddSong(3, liked: false, spotifyId: TrackId(3), owner: member);
        h.AddMirror(3, baseLiked: true, trackId: TrackId(3), owner: member);

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        Assert.Empty(h.Spotify.Saved);
    }

    [Fact]
    public async Task A_soft_deleted_song_is_never_touched_on_spotify()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1), deleted: true);
        h.AddSong(2, liked: true, spotifyId: TrackId(2), deleted: true);
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        Assert.Contains(TrackId(1), h.Spotify.Saved);
    }

    // ── Which track ──────────────────────────────────────────────────────────

    [Fact]
    public async Task The_songs_own_spotify_id_is_the_track_whatever_the_liked_songs_match_cache_says()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(9), isrc: "USRC17607839");
        h.AddMatch(TrackId(2), songId: 1, addedToLiked: true, confidence: 0.95);
        h.Isrc.Map["USRC17607839"] = TrackId(7);

        await h.SweepAsync();

        Assert.Equal([TrackId(9)], h.Spotify.Saved.ToList());
        Assert.Equal(TrackId(9), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Equal(0, h.Isrc.Calls);
    }

    [Fact]
    public async Task A_song_with_only_an_isrc_is_resolved_through_it()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USRC17607839");
        h.Isrc.Map["USRC17607839"] = TrackId(7);

        await h.SweepAsync();

        Assert.Contains(TrackId(7), h.Spotify.Saved);
        Assert.Equal(TrackId(7), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_song_nothing_identifies_is_not_looked_up_again_for_seven_days()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USRC17607839");

        await h.SweepAsync();
        await h.SweepAsync();

        Assert.Equal(1, h.Isrc.Calls);
        var row = await h.MirrorAsync(1);
        Assert.Null(row.SpotifyTrackId);
        Assert.Null(row.LastSyncedLiked);
        Assert.NotNull(row.ResolveAttemptedAtUtc);
        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op is "contains" or "save");

        await h.BackdateAttemptAsync(1, TimeSpan.FromDays(8));
        await h.SweepAsync();
        Assert.Equal(2, h.Isrc.Calls);
    }

    [Fact]
    public async Task A_catalog_that_does_not_answer_is_not_asked_about_the_rest_of_the_sweep()
    {
        var h = new Harness();
        for (var i = 1; i <= 3; i++)
            h.AddSong(i, liked: true, isrc: $"USRC1760783{i}");
        h.Isrc.Answers = false;

        await h.SweepAsync();

        Assert.Equal(1, h.Isrc.Calls);
        Assert.Null(await h.FindMirrorAsync(1));
    }

    [Fact]
    public async Task An_id_the_catalog_could_not_have_issued_is_ignored()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: "not-a-track-id");

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Saved);
    }

    // ── Already liked through a linked track ─────────────────────────────────

    [Fact]
    public async Task A_copy_whose_isrc_names_another_release_takes_the_track_its_twin_is_liked_as()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddSong(2, liked: true, isrc: "USSM11506105");
        h.Isrc.Map["USSM11506105"] = TrackId(2);
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        Assert.Equal(TrackId(1), (await h.MirrorAsync(2)).SpotifyTrackId);
        Assert.True((await h.MirrorAsync(2)).LastSyncedLiked);
        Assert.Equal(0, h.Isrc.Calls);
    }

    [Fact]
    public async Task A_song_is_already_liked_as_the_track_its_wishlist_item_downloaded()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(2));
        h.AddWishlistItem(TrackId(1), songId: 1, WishlistItemStatus.Downloaded);
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        Assert.Equal(TrackId(1), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_track_matched_to_the_song_only_by_name_is_no_link_even_when_spotify_holds_it()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(3));
        h.AddMatch(TrackId(1), songId: 1, addedToLiked: true, confidence: 1, source: SpotifyLibraryComparisonService.SourceLikedSync);
        h.AddWishlistItem(TrackId(2), songId: 1, WishlistItemStatus.SkippedOwned);
        h.Spotify.Saved.UnionWith([TrackId(1), TrackId(2)]);

        await h.SweepAsync();

        Assert.Contains(TrackId(3), h.Spotify.Saved);
        Assert.Equal(TrackId(3), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Fact]
    public async Task Duplicates_of_one_recording_are_liked_as_whichever_track_spotify_holds()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddSong(2, liked: true, spotifyId: TrackId(2), duplicateOf: 1);
        h.AddSong(3, liked: true, spotifyId: TrackId(3), duplicateOf: 1);
        h.Spotify.Saved.Add(TrackId(3));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        foreach (var song in new[] { 1, 2, 3 })
            Assert.Equal(TrackId(3), (await h.MirrorAsync(song)).SpotifyTrackId);
    }

    [Fact]
    public async Task Duplicates_liked_in_one_sweep_with_none_on_spotify_save_one_track()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddSong(2, liked: true, spotifyId: TrackId(2), duplicateOf: 1);
        h.AddSong(3, liked: true, spotifyId: TrackId(3), duplicateOf: 1);

        await h.SweepAsync();

        var saved = Assert.Single(h.Spotify.Saved);
        foreach (var song in new[] { 1, 2, 3 })
            Assert.Equal(saved, (await h.MirrorAsync(song)).SpotifyTrackId);
    }

    [Fact]
    public async Task Copies_sharing_a_track_spotify_refuses_save_their_next_one_in_the_same_sweep()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddSong(2, liked: true, spotifyId: TrackId(2), duplicateOf: 1);
        h.Spotify.Poison = TrackId(1);

        await h.SweepAsync();

        Assert.Equal([TrackId(2)], h.Spotify.Saved.ToList());
        foreach (var song in new[] { 1, 2 })
        {
            var row = await h.MirrorAsync(song);
            Assert.Equal(TrackId(2), row.SpotifyTrackId);
            Assert.True(row.LastSyncedLiked);
        }
    }

    [Fact]
    public async Task After_a_refusal_a_copy_takes_a_track_saved_earlier_in_the_sweep_before_another()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(24), isrc: "USSM11506105");
        h.AddSong(2, liked: true, spotifyId: TrackId(25));
        h.AddSong(3, liked: false, spotifyId: TrackId(26), isrc: "USSM11506105");
        h.AddSong(4, liked: true, spotifyId: TrackId(25), isrc: "USSM11506105");
        h.Spotify.Poison = TrackId(24);

        await h.SweepAsync();

        Assert.Equal([TrackId(25)], h.Spotify.Saved.ToList());
        foreach (var song in new[] { 1, 4 })
            Assert.Equal(TrackId(25), (await h.MirrorAsync(song)).SpotifyTrackId);
    }

    [Fact]
    public async Task Copies_of_one_recording_save_one_track_whatever_other_recordings_picked()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(2));
        h.AddSong(2, liked: true, spotifyId: TrackId(4));
        h.AddSong(3, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddSong(4, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddWishlistItem(TrackId(2), songId: 3, WishlistItemStatus.Downloaded);
        h.AddWishlistItem(TrackId(4), songId: 4, WishlistItemStatus.Downloaded);

        await h.SweepAsync();

        Assert.Equal((await h.MirrorAsync(3)).SpotifyTrackId, (await h.MirrorAsync(4)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_recording_reaches_every_song_joined_to_it_through_isrcs_and_duplicates()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USRC17607839");
        h.AddSong(2, liked: false, isrc: "USRC17607839");
        h.AddSong(3, liked: false, spotifyId: TrackId(3), duplicateOf: 2);
        h.Isrc.Map["USRC17607839"] = TrackId(9);
        h.Spotify.Saved.Add(TrackId(3));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        Assert.Equal(TrackId(3), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_duplicate_of_a_duplicate_reaches_the_song_it_points_at()
    {
        var h = new Harness();
        h.AddSong(3, liked: false);
        h.AddSong(2, liked: false, spotifyId: TrackId(2), duplicateOf: 3);
        h.AddSong(1, liked: true, spotifyId: TrackId(1), duplicateOf: 2);
        h.Spotify.Saved.Add(TrackId(2));

        await h.SweepAsync();

        Assert.Equal([TrackId(2)], h.Spotify.Saved.ToList());
        Assert.Equal(TrackId(2), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Fact]
    public async Task Isrcs_join_a_recording_whatever_their_case()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1), isrc: "ussm11506105");
        h.AddSong(2, liked: true, isrc: "USSM11506105");
        h.Isrc.Map["USSM11506105"] = TrackId(2);
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.Equal([TrackId(1)], h.Spotify.Saved.ToList());
        Assert.Equal(TrackId(1), (await h.MirrorAsync(2)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_rate_limit_on_a_later_question_keeps_the_adoptions_spotify_already_confirmed()
    {
        var h = new Harness();
        for (var i = 1; i <= 41; i++)
        {
            h.AddSong(i, liked: true, spotifyId: TrackId(i));
            h.Spotify.Saved.Add(TrackId(i));
        }
        h.Spotify.ContainsCallsPerSweep = 1;

        Assert.True((await h.SweepAsync()).RateLimited);
        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        for (var i = 1; i <= 41; i++)
            Assert.True((await h.MirrorAsync(i)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_liked_duplicate_with_no_id_keeps_the_track_its_unliked_copy_was_saved_as()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, isrc: "USSM11506105");
        h.AddSong(2, liked: true, duplicateOf: 1);
        h.AddMirror(1, baseLiked: true, trackId: TrackId(9));
        h.Spotify.Saved.Add(TrackId(9));

        await h.SweepAsync();

        Assert.Equal([TrackId(9)], h.Spotify.Saved.ToList());
    }

    [Fact]
    public async Task A_liked_song_anywhere_in_the_recording_keeps_an_unliked_copys_track()
    {
        var h = new Harness();
        h.AddSong(2, liked: false, isrc: "USSM11506105");
        h.AddSong(1, liked: false, spotifyId: TrackId(1), duplicateOf: 2);
        h.AddSong(3, liked: true, spotifyId: TrackId(3), isrc: "USSM11506105");
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.AddMirror(3, baseLiked: true, trackId: TrackId(3));
        h.Spotify.Saved.UnionWith([TrackId(1), TrackId(3)]);

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "remove");
    }

    [Fact]
    public async Task A_twin_liked_later_takes_the_track_the_mirror_saved_for_its_copy()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.Isrc.Map["USSM11506105"] = TrackId(9);
        await h.SweepAsync();

        h.AddSong(2, liked: true, spotifyId: TrackId(2), isrc: "USSM11506105");
        await h.SweepAsync();

        Assert.Equal([TrackId(9)], h.Spotify.Saved.ToList());
        Assert.Equal(TrackId(9), (await h.MirrorAsync(2)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_song_reaches_the_duplicates_further_down_its_chain()
    {
        var h = new Harness();
        h.AddSong(1, liked: true);
        h.AddSong(2, liked: false, duplicateOf: 1);
        h.AddSong(3, liked: false, spotifyId: TrackId(3), duplicateOf: 2);
        h.Spotify.Saved.Add(TrackId(3));

        await h.SweepAsync();

        Assert.Equal(TrackId(3), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
    }

    [Fact]
    public async Task A_deleted_copy_lends_no_track()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105", deleted: true);
        h.AddSong(2, liked: true, spotifyId: TrackId(2), isrc: "USSM11506105");
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.Equal(TrackId(2), (await h.MirrorAsync(2)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_deleted_copy_still_joins_the_live_copies_on_either_side_of_it()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddSong(2, liked: false, isrc: "USSM11506105", deleted: true);
        h.AddSong(3, liked: false, spotifyId: TrackId(3), duplicateOf: 2);
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.AddMirror(3, baseLiked: true, trackId: TrackId(3));
        h.Spotify.Saved.UnionWith([TrackId(1), TrackId(3)]);

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "remove");
    }

    [Fact]
    public async Task An_audio_confirmed_link_joins_a_song_the_library_builder_flagged()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.AddSong(2, liked: false, spotifyId: TrackId(2), isrc: "USSM11506105");
        h.AddSong(3, liked: false, spotifyId: TrackId(3), duplicateOf: 2, flaggedBy: DuplicateFlagOwner.LibraryBuilder);
        h.AddDuplicateLink(2, 3, DuplicateConfidence.Confirmed);
        h.Spotify.Saved.Add(TrackId(3));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        Assert.Equal(TrackId(3), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Theory]
    [InlineData(DuplicateConfidence.Suspected, DuplicateLinkStatus.Active)]
    [InlineData(DuplicateConfidence.Confirmed, DuplicateLinkStatus.Dismissed)]
    public async Task A_suspected_or_dismissed_duplicate_link_is_no_link(DuplicateConfidence confidence, DuplicateLinkStatus status)
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddSong(2, liked: false, spotifyId: TrackId(2));
        h.AddDuplicateLink(1, 2, confidence, status);
        h.Spotify.Saved.Add(TrackId(2));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
    }

    [Fact]
    public async Task A_song_takes_no_track_from_one_the_owner_dismissed_as_its_duplicate_though_they_share_an_isrc()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddSong(2, liked: false, spotifyId: TrackId(2), isrc: "USSM11506105");
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.Spotify.Saved.Add(TrackId(2));

        await h.SweepAsync();

        Assert.Contains(TrackId(1), h.Spotify.Saved);
        Assert.Equal(TrackId(1), (await h.MirrorAsync(1)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_song_takes_no_track_of_one_the_owner_dismissed_through_a_third_song_liked_as_it()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.AddSong(2, liked: false, spotifyId: TrackId(2), isrc: "USSM11506105");
        h.AddSong(3, liked: true, isrc: "USSM11506105");
        h.AddMirror(3, baseLiked: true, trackId: TrackId(2));
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.Isrc.Map["USSM11506105"] = TrackId(9);
        h.Spotify.Saved.Add(TrackId(2));

        await h.SweepAsync();

        Assert.Equal(TrackId(9), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Contains(TrackId(9), h.Spotify.Saved);
    }

    [Fact]
    public async Task A_song_takes_no_track_from_an_audio_confirmed_copy_of_one_the_owner_dismissed()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.AddSong(2, liked: false, isrc: "USSM11506105");
        h.AddSong(3, liked: false, spotifyId: TrackId(3), isrc: "USSM11506105", duplicateOf: 2);
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.Isrc.Map["USSM11506105"] = TrackId(9);
        h.Spotify.Saved.Add(TrackId(3));

        await h.SweepAsync();

        Assert.Equal(TrackId(9), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Contains(TrackId(9), h.Spotify.Saved);
    }

    [Fact]
    public async Task Songs_the_owner_dismissed_as_duplicates_each_save_their_own_track_in_one_sweep()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddSong(2, liked: true, spotifyId: TrackId(2), isrc: "USSM11506105");
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);

        await h.SweepAsync();

        Assert.Equal(new[] { TrackId(1), TrackId(2) }, h.Spotify.Saved.OrderBy(x => x));
        Assert.Equal(TrackId(1), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Equal(TrackId(2), (await h.MirrorAsync(2)).SpotifyTrackId);
    }

    [Fact]
    public async Task Confirmed_copies_kept_off_different_tracks_by_dismissals_save_one_track_both_can_take()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.AddSong(2, liked: true, isrc: "USSM11506105");
        h.AddSong(3, liked: false, spotifyId: TrackId(3), isrc: "USSM11506105");
        h.AddSong(4, liked: false, spotifyId: TrackId(4), isrc: "USSM11506105");
        h.AddSong(5, liked: false, spotifyId: TrackId(5), isrc: "USSM11506105");
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Confirmed);
        h.AddDuplicateLink(1, 3, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.AddDuplicateLink(2, 4, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);

        await h.SweepAsync();

        Assert.Equal(TrackId(5), Assert.Single(h.Spotify.Saved));
        Assert.Equal(TrackId(5), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Equal(TrackId(5), (await h.MirrorAsync(2)).SpotifyTrackId);
    }

    [Fact]
    public async Task Copies_a_dismissal_keeps_apart_from_a_third_song_still_save_one_track_between_them()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddSong(2, liked: true, spotifyId: TrackId(2), isrc: "USSM11506105");
        h.AddSong(3, liked: true, spotifyId: TrackId(3), isrc: "USSM11506105", duplicateOf: 1);
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.AddDuplicateLink(2, 3, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);

        await h.SweepAsync();

        Assert.Equal(new[] { TrackId(1), TrackId(2) }, h.Spotify.Saved.OrderBy(x => x));
        Assert.Equal(TrackId(1), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Equal(TrackId(2), (await h.MirrorAsync(2)).SpotifyTrackId);
        Assert.Equal(TrackId(1), (await h.MirrorAsync(3)).SpotifyTrackId);
    }

    [Fact]
    public async Task After_a_refusal_confirmed_copies_take_a_track_both_can_before_one_saved_for_another_song()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.AddSong(2, liked: true, isrc: "USSM11506105");
        h.AddSong(3, liked: true, isrc: "USSM11506105");
        h.AddSong(4, liked: false, spotifyId: TrackId(4), isrc: "USSM11506105");
        h.AddSong(5, liked: false, spotifyId: TrackId(5), isrc: "USSM11506105");
        h.AddSong(6, liked: false, spotifyId: TrackId(6), isrc: "USSM11506105");
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Confirmed);
        h.AddDuplicateLink(2, 6, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.AddDuplicateLink(3, 4, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.AddDuplicateLink(3, 5, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.Spotify.Poison = TrackId(4);

        await h.SweepAsync();

        Assert.Equal(TrackId(5), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Equal(TrackId(5), (await h.MirrorAsync(2)).SpotifyTrackId);
        Assert.Equal(TrackId(6), (await h.MirrorAsync(3)).SpotifyTrackId);
        Assert.Equal(new[] { TrackId(5), TrackId(6) }, h.Spotify.Saved.OrderBy(x => x));
    }

    [Fact]
    public async Task Confirmed_copies_take_a_track_they_share_before_one_a_third_song_could_take_with_either()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.AddSong(2, liked: true, isrc: "USSM11506105");
        h.AddSong(3, liked: true, spotifyId: TrackId(3), isrc: "USSM11506105");
        h.AddSong(4, liked: false, spotifyId: TrackId(4), isrc: "USSM11506105");
        h.AddSong(5, liked: false, spotifyId: TrackId(5), isrc: "USSM11506105");
        h.AddDuplicateLink(1, 2, DuplicateConfidence.Confirmed);
        h.AddDuplicateLink(1, 4, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.AddDuplicateLink(2, 3, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);
        h.AddDuplicateLink(3, 5, DuplicateConfidence.Suspected, DuplicateLinkStatus.Dismissed);

        await h.SweepAsync();

        Assert.Equal(TrackId(5), (await h.MirrorAsync(1)).SpotifyTrackId);
        Assert.Equal(TrackId(5), (await h.MirrorAsync(2)).SpotifyTrackId);
        Assert.Equal(TrackId(3), (await h.MirrorAsync(3)).SpotifyTrackId);
        Assert.Equal(new[] { TrackId(3), TrackId(5) }, h.Spotify.Saved.OrderBy(x => x));
    }

    [Fact]
    public async Task A_save_spotify_refused_does_not_pin_the_song_to_that_track()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.Isrc.Map["USSM11506105"] = TrackId(1);
        h.Spotify.Poison = TrackId(1);
        await h.SweepAsync();
        Assert.Empty(h.Spotify.Saved);

        h.Isrc.Map["USSM11506105"] = TrackId(2);
        await h.SweepAsync();

        Assert.Equal([TrackId(2)], h.Spotify.Saved.ToList());
    }

    [Fact]
    public async Task A_track_recorded_for_another_account_is_no_link()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USSM11506105");
        h.AddSong(2, liked: false, isrc: "USSM11506105");
        h.AddMirror(2, baseLiked: true, trackId: TrackId(9), account: "old");
        h.Isrc.Map["USSM11506105"] = TrackId(5);

        await h.SweepAsync();

        Assert.Equal([TrackId(5)], h.Spotify.Saved.ToList());
    }

    [Fact]
    public async Task A_duplicate_the_library_builder_flagged_by_path_or_position_is_no_link()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.AddSong(2, liked: true, spotifyId: TrackId(2), duplicateOf: 1, flaggedBy: DuplicateFlagOwner.LibraryBuilder);
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.Contains(TrackId(2), h.Spotify.Saved);
        Assert.Equal(TrackId(2), (await h.MirrorAsync(2)).SpotifyTrackId);
    }

    [Fact]
    public async Task A_song_with_no_id_of_its_own_saves_its_linked_track_rather_than_another_release()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, isrc: "USRC17607839");
        h.AddWishlistItem(TrackId(1), songId: 1, WishlistItemStatus.Downloaded);
        h.Isrc.Map["USRC17607839"] = TrackId(2);

        await h.SweepAsync();

        Assert.Equal([TrackId(1)], h.Spotify.Saved.ToList());
        Assert.Equal(0, h.Isrc.Calls);
    }

    [Fact]
    public async Task Unliking_one_copy_keeps_the_track_its_twin_is_liked_as_and_unliking_both_removes_it()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "USSM11506105");
        h.AddSong(2, liked: true, isrc: "USSM11506105");
        h.Spotify.Saved.Add(TrackId(1));
        await h.SweepAsync();

        await h.SetLikedAsync(2, false);
        await h.SweepAsync();
        Assert.Contains(TrackId(1), h.Spotify.Saved);

        await h.SetLikedAsync(1, false);
        await h.SweepAsync();
        Assert.DoesNotContain(TrackId(1), h.Spotify.Saved);
        Assert.False((await h.MirrorAsync(1)).LastSyncedLiked);
        Assert.False((await h.MirrorAsync(2)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_liked_duplicate_keeps_the_track_of_an_unliked_copy()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddSong(2, liked: true, spotifyId: TrackId(2), duplicateOf: 1);
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1));
        h.AddMirror(2, baseLiked: true, trackId: TrackId(2));
        h.Spotify.Saved.UnionWith([TrackId(1), TrackId(2)]);

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "remove");
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [PostgresFact]
    public async Task Linked_tracks_are_found_and_kept_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var h = new Harness(() => database.NewContext());
        h.AddSong(1, liked: true, spotifyId: TrackId(1), isrc: "ussm11506105");
        h.AddSong(2, liked: true, isrc: "USSM11506105");
        h.AddSong(3, liked: true, spotifyId: TrackId(3), duplicateOf: 1);
        h.AddSong(4, liked: true, spotifyId: TrackId(5));
        h.AddWishlistItem(TrackId(4), songId: 4, WishlistItemStatus.Downloaded);
        h.AddSong(5, liked: true);
        h.AddDuplicateLink(4, 5, DuplicateConfidence.Confirmed);
        h.Isrc.Map["USSM11506105"] = TrackId(2);
        h.AddSong(6, liked: false, spotifyId: TrackId(6), isrc: "\tgbaym0000001\r\n");
        h.AddSong(7, liked: true, isrc: " GBAYM0000001");
        h.Spotify.Saved.UnionWith([TrackId(1), TrackId(4), TrackId(6)]);

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op == "save");
        Assert.Equal(TrackId(6), (await h.MirrorAsync(7)).SpotifyTrackId);
        Assert.Equal(TrackId(1), (await h.MirrorAsync(2)).SpotifyTrackId);
        Assert.Equal(TrackId(1), (await h.MirrorAsync(3)).SpotifyTrackId);
        Assert.Equal(TrackId(4), (await h.MirrorAsync(4)).SpotifyTrackId);
        Assert.Equal(TrackId(4), (await h.MirrorAsync(5)).SpotifyTrackId);

        await h.SetLikedAsync(1, false);
        await h.SetLikedAsync(2, false);
        await h.SweepAsync();
        Assert.Contains(TrackId(1), h.Spotify.Saved);

        await h.SetLikedAsync(3, false);
        await h.SweepAsync();
        Assert.DoesNotContain(TrackId(1), h.Spotify.Saved);
    }

    // ── Failures and batching ────────────────────────────────────────────────

    [Fact]
    public async Task A_failed_save_leaves_the_base_so_the_next_sweep_tries_again()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.Spotify.SaveFailure = new HttpRequestException("boom", null, HttpStatusCode.BadRequest);

        await h.SweepAsync();
        var rejected = await h.MirrorAsync(1);
        Assert.Null(rejected.LastSyncedLiked);
        Assert.Null(rejected.PendingLiked);
        Assert.Empty(h.Spotify.Saved);

        h.Spotify.SaveFailure = null;
        await h.SweepAsync();
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
        Assert.Contains(TrackId(1), h.Spotify.Saved);
    }

    [Fact]
    public async Task One_rejected_track_does_not_hold_back_the_others_in_its_batch()
    {
        var h = new Harness();
        for (var i = 1; i <= 3; i++)
            h.AddSong(i, liked: true, spotifyId: TrackId(i));
        h.Spotify.Poison = TrackId(2);

        await h.SweepAsync();

        Assert.Equal(new[] { TrackId(1), TrackId(3) }, h.Spotify.Saved.OrderBy(x => x));
        Assert.True((await h.MirrorAsync(1)).LastSyncedLiked);
        Assert.Null((await h.MirrorAsync(2)).LastSyncedLiked);
        Assert.True((await h.MirrorAsync(3)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_rate_limit_ends_the_sweep_quietly_and_leaves_every_base_alone()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));
        h.Spotify.SaveFailure = new SpotifyRateLimitException("slow down", TimeSpan.FromHours(2));

        var result = await h.SweepAsync();

        Assert.Equal(new SpotifyLikeMirrorSweepResult(RateLimited: true, TimeSpan.FromHours(2)), result);
        Assert.Null((await h.MirrorAsync(1)).LastSyncedLiked);
    }

    [Fact]
    public async Task A_sweep_spotify_did_not_rate_limit_asks_for_no_pause()
    {
        var h = new Harness();
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        Assert.False((await h.SweepAsync()).RateLimited);
    }

    [Fact]
    public async Task A_write_left_pending_for_another_account_is_not_settled_against_this_one()
    {
        var h = new Harness();
        h.AddSong(1, liked: false, spotifyId: TrackId(1));
        h.AddMirror(1, baseLiked: true, trackId: TrackId(1), account: "old", pendingLiked: false);
        h.Spotify.Saved.Add(TrackId(1));

        await h.SweepAsync();

        Assert.DoesNotContain(h.Spotify.Calls, c => c.Op != "me");
        var row = await h.MirrorAsync(1);
        Assert.Equal("old", row.SpotifyAccountId);
        Assert.False(row.PendingLiked);
    }

    [Fact]
    public async Task Spotify_refusing_the_request_ends_the_sweep_without_retrying_each_track()
    {
        var h = new Harness();
        for (var i = 1; i <= 5; i++)
            h.AddSong(i, liked: true, spotifyId: TrackId(i));
        h.Spotify.SaveFailure = new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden);

        await h.SweepAsync();

        Assert.Single(h.Spotify.Calls, c => c.Op == "save");
    }

    [Fact]
    public async Task Calls_to_spotify_carry_at_most_forty_tracks()
    {
        var h = new Harness();
        for (var i = 1; i <= 85; i++)
            h.AddSong(i, liked: true, spotifyId: TrackId(i));

        await h.SweepAsync();

        Assert.Equal([40, 40, 5], h.Spotify.Calls.Where(c => c.Op == "contains").Select(c => c.Ids.Count).ToArray());
        Assert.Equal([40, 40, 5], h.Spotify.Calls.Where(c => c.Op == "save").Select(c => c.Ids.Count).ToArray());
        Assert.Equal(85, h.Spotify.Saved.Count);
    }

    // ── Gate ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Without_the_library_modify_scope_nothing_is_sent()
    {
        var h = new Harness(scopes: "user-library-read playlist-read-private");
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Calls);
    }

    [Fact]
    public async Task A_connection_made_before_scopes_were_recorded_is_treated_as_lacking_the_scope()
    {
        var h = new Harness(scopes: null);
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Calls);
    }

    [Fact]
    public async Task Turning_the_module_off_stops_the_sweep()
    {
        var h = new Harness { ModuleEnabled = false };
        h.AddSong(1, liked: true, spotifyId: TrackId(1));

        await h.SweepAsync();

        Assert.Empty(h.Spotify.Calls);
    }

    // ── Harness ──────────────────────────────────────────────────────────────

    private sealed class Harness
    {
        private readonly Func<MusicHoarderDbContext> _db;

        public FakeSpotify Spotify { get; } = new();
        public FakeIsrc Isrc { get; } = new();
        public bool ModuleEnabled { get; set; } = true;

        public Harness(string? scopes = "user-library-read user-library-modify")
            : this(InMemory(), scopes)
        {
        }

        public Harness(Func<MusicHoarderDbContext> db, string? scopes = "user-library-read user-library-modify")
        {
            _db = db;
            using var context = Db();
            context.SpotifySettings.Add(new SpotifySettings
            {
                OwnerUserId = Owner,
                AccessToken = "a",
                RefreshToken = "r",
                GrantedScopes = scopes,
            });
            context.SaveChanges();
        }

        private static Func<MusicHoarderDbContext> InMemory()
        {
            var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
            return () => new MusicHoarderDbContext(options);
        }

        private MusicHoarderDbContext Db() => _db();

        public void AddSong(
            int id, bool liked, string? spotifyId = null, string? isrc = null, Guid? owner = null, bool deleted = false,
            int? duplicateOf = null, DuplicateFlagOwner flaggedBy = DuplicateFlagOwner.Detection)
        {
            using var db = Db();
            db.Songs.Add(new SongMetadata
            {
                Id = id,
                OwnerUserId = owner ?? Owner,
                SourcePath = $"/music/song{id}.mp3",
                FileSizeBytes = 1000,
                FileName = $"song{id}",
                Extension = ".mp3",
                LastModifiedUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow,
                SpotifyId = spotifyId,
                Isrc = isrc,
                LikedAtUtc = liked ? DateTime.UtcNow : null,
                DeletedAtUtc = deleted ? DateTime.UtcNow : null,
                IsDuplicate = duplicateOf is not null,
                DuplicateOfId = duplicateOf,
                DuplicateFlaggedBy = flaggedBy,
            });
            db.SaveChanges();
        }

        public void AddMirror(
            int songId, bool baseLiked, string? trackId, string account = Account, Guid? owner = null, bool? pendingLiked = null)
        {
            using var db = Db();
            db.SpotifyLikeMirrors.Add(new SpotifyLikeMirror
            {
                OwnerUserId = owner ?? Owner,
                SongId = songId,
                SpotifyAccountId = account,
                SpotifyTrackId = trackId,
                LastSyncedLiked = baseLiked,
                PendingLiked = pendingLiked,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        public void AddMatch(
            string trackId, int songId, bool addedToLiked, double confidence,
            string source = SpotifyLibraryComparisonService.SourceApiPage)
        {
            using var db = Db();
            db.SpotifyTrackLibraryMatches.Add(new SpotifyTrackLibraryMatch
            {
                OwnerUserId = Owner,
                SpotifyTrackId = trackId,
                MatchStatus = (int)ComparisonMatchStatus.InLibrary,
                Source = source,
                MatchedSongId = songId,
                MatchConfidence = confidence,
                SpotifyAddedAtUtc = addedToLiked ? DateTime.UtcNow : null,
                UpdatedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        public void AddWishlistItem(string trackId, int songId, WishlistItemStatus status)
        {
            using var db = Db();
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = Owner,
                SpotifyTrackId = trackId,
                Status = status,
                DownloadedSongId = songId,
            });
            db.SaveChanges();
        }

        public void AddDuplicateLink(
            int songId, int otherSongId, DuplicateConfidence confidence,
            DuplicateLinkStatus status = DuplicateLinkStatus.Active)
        {
            using var db = Db();
            db.SongDuplicateLinks.Add(new SongDuplicateLink
            {
                OwnerUserId = Owner,
                SongIdLow = Math.Min(songId, otherSongId),
                SongIdHigh = Math.Max(songId, otherSongId),
                Confidence = confidence,
                Status = status,
                DetectedAtUtc = DateTime.UtcNow,
            });
            db.SaveChanges();
        }

        public async Task SetLikedAsync(int songId, bool liked)
        {
            await using var db = Db();
            var song = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == songId);
            song.LikedAtUtc = liked ? DateTime.UtcNow : null;
            await db.SaveChangesAsync();
        }

        public async Task<SpotifyLikeMirrorSweepResult> SweepAsync()
        {
            await using var db = Db();
            var reconciler = new SpotifyLikeMirrorReconciler(
                db, Spotify, Isrc, new TestOwnerLookupService(), NullLogger<SpotifyLikeMirrorReconciler>.Instance,
                new FakeRegistry(() => ModuleEnabled));
            return await reconciler.ReconcileAsync(default);
        }

        public async Task<SpotifyLikeMirror> MirrorAsync(int songId) =>
            await FindMirrorAsync(songId) ?? throw new InvalidOperationException($"Song {songId} has no mirror row.");

        public async Task<SpotifyLikeMirror?> FindMirrorAsync(int songId)
        {
            await using var db = Db();
            return await db.SpotifyLikeMirrors.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(m => m.SongId == songId);
        }

        public async Task BackdateAttemptAsync(int songId, TimeSpan age)
        {
            await using var db = Db();
            var row = await db.SpotifyLikeMirrors.IgnoreQueryFilters().SingleAsync(m => m.SongId == songId);
            row.ResolveAttemptedAtUtc = DateTime.UtcNow - age;
            await db.SaveChangesAsync();
        }
    }

    private sealed class FakeSpotify : ISpotifyApiService, ISpotifyLibraryWriter
    {
        public HashSet<string> Saved { get; } = [];
        public List<(string Op, IReadOnlyList<string> Ids)> Calls { get; } = [];
        public Exception? SaveFailure { get; set; }
        public int? ContainsCallsPerSweep { get; set; }
        private int _containsCalls;
        public string? Poison { get; set; }

        public string AccountId => Account;

        public Task<ISpotifyLibraryWriter> BindLibraryAsync(CancellationToken ct = default)
        {
            Calls.Add(("me", []));
            _containsCalls = 0;
            return Task.FromResult<ISpotifyLibraryWriter>(this);
        }

        public Task<IReadOnlyList<bool>> ContainsAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            Calls.Add(("contains", trackIds));
            if (++_containsCalls > ContainsCallsPerSweep)
                throw new SpotifyRateLimitException("slow down", TimeSpan.FromMinutes(1));
            return Task.FromResult<IReadOnlyList<bool>>(trackIds.Select(Saved.Contains).ToList());
        }

        public Task SaveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            Calls.Add(("save", trackIds));
            if (SaveFailure is not null)
                return Task.FromException(SaveFailure);
            if (Poison is not null && trackIds.Contains(Poison))
                return Task.FromException(new HttpRequestException("bad id", null, HttpStatusCode.BadRequest));
            Saved.UnionWith(trackIds);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(IReadOnlyList<string> trackIds, CancellationToken ct = default)
        {
            Calls.Add(("remove", trackIds));
            Saved.ExceptWith(trackIds);
            return Task.CompletedTask;
        }

        public Task<SpotifyLikedSongsResponse> GetLikedSongsAsync(int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistsResponse> GetPlaylistsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistTracksResponse> GetPlaylistTracksAsync(string playlistId, int offset = 0, int limit = 50, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpotifyPlaylistLookupResult> GetPlaylistAsync(string playlistId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeIsrc : ISpotifyIsrcResolver
    {
        public Dictionary<string, string> Map { get; } = [];
        public bool Answers { get; set; } = true;
        public int Calls { get; private set; }

        public Task<SpotifyIsrcLookup> LookupTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default)
        {
            Calls++;
            if (!Answers)
                return Task.FromResult(SpotifyIsrcLookup.Unanswered);
            return Task.FromResult(isrc is not null && Map.TryGetValue(isrc, out var id)
                ? SpotifyIsrcLookup.Found(id)
                : SpotifyIsrcLookup.NotFound);
        }

        public Task<string?> ResolveTrackIdByIsrcAsync(string? isrc, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeRegistry(Func<bool> enabled) : IProviderRegistry
    {
        public Task<bool> IsEnabledAsync(string moduleId, CancellationToken ct = default) => Task.FromResult(enabled());

        public event Action<ProviderCategory>? Changed { add { } remove { } }
        public Task<bool> HasAnyEnabledAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> GetPriorityAsync(string moduleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> GetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<T>> GetEnabledAsync<T>(ProviderCategory category, IEnumerable<T> candidates, Func<T, string> moduleIdOf, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ProviderModuleState?> SetEnabledAsync(string moduleId, bool? enabled, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ReorderCategoryAsync(ProviderCategory category, IReadOnlyList<string> orderedModuleIds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProviderModuleState>> ResetCategoryAsync(ProviderCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> WaitForChangeOrDelayAsync(ProviderCategory category, TimeSpan delay, CancellationToken ct = default, Task? observedChange = null) => throw new NotSupportedException();
    }
}
