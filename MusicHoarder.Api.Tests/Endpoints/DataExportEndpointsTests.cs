using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Persistence;
using Npgsql;

namespace MusicHoarder.Api.Tests.Endpoints;

/// <summary>What a person's own data export holds, and that nobody else's data or any secret is in it.</summary>
public class DataExportEndpointsTests
{
    private static readonly DateTime When = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private static CurrentUser Alice => TestChat.Member(TestUsers.FriendId, "Alice");
    private static CurrentUser Bob => TestChat.Member(TestUsers.SecondFriendId, "Bob");

    [PostgresFact]
    public async Task A_member_gets_every_kind_of_row_they_have_and_none_of_anyone_elses()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 2);

        var outcome = await SendAsync(pg, Alice);

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        var file = outcome.Body!.Value;
        Assert.Equal("alice@test.local", file.GetProperty("account").GetProperty("email").GetString());
        Assert.Equal(["Alice song 0", "Alice song 1"], Texts(file, "songs", "title"));
        Assert.Equal(3, file.GetProperty("songs")[0].GetProperty("playCount").GetInt32());
        Assert.Equal(["Bob song 0"], Texts(file, "sharedSongs", "title"));
        Assert.Equal(["Alice played"], Texts(file, "listeningHistory", "title"));
        Assert.Equal(["Alice skipped"], Texts(file, "skips", "title"));
        var playlist = Assert.Single(file.GetProperty("playlists").EnumerateArray());
        Assert.Equal("Alice list", playlist.GetProperty("name").GetString());
        Assert.Equal(["Alice song 1", "Alice song 0"], Texts(playlist, "songs", "title"));
        Assert.Equal(["Alice wish"], Texts(file, "requests", "title"));
        var link = Assert.Single(file.GetProperty("shareLinks").EnumerateArray());
        Assert.Equal((2, 1), (link.GetProperty("opened").GetInt32(), link.GetProperty("played").GetInt32()));
        Assert.Equal(["Bob"], Texts(file, "librarySharing", "sharedWith"));
        Assert.Equal(["Bob"], Texts(file, "sharedWithMe", "sharedBy"));
        Assert.Equal("Alice now", file.GetProperty("queue").GetProperty("current").GetProperty("title").GetString());
        Assert.Equal(["Alice song 1", "Alice song 0"], Texts(file.GetProperty("queue"), "songs", "title"));
        Assert.Equal(["Alice report"], Texts(file, "songReports", "note"));
        var message = Assert.Single(file.GetProperty("messagesSent").EnumerateArray());
        Assert.Equal("Alice wrote", message.GetProperty("text").GetString());
        Assert.Equal("Bob", Assert.Single(message.GetProperty("to").EnumerateArray()).GetString());
        Assert.Equal("Alice song 0", message.GetProperty("sharedSong").GetProperty("title").GetString());
        var lastFm = file.GetProperty("connections").GetProperty("lastFm");
        Assert.True(lastFm.GetProperty("connected").GetBoolean());
        Assert.Equal("alice-fm", lastFm.GetProperty("username").GetString());
        Assert.True(file.GetProperty("connections").GetProperty("spotify").GetProperty("connected").GetBoolean());
        var devices = file.GetProperty("notificationDevices");
        Assert.Equal(When, Assert.Single(devices.GetProperty("browsers").EnumerateArray()).GetProperty("createdAtUtc").GetDateTime());
        Assert.Equal(When, Assert.Single(devices.GetProperty("iPhoneApps").EnumerateArray()).GetProperty("lastDeliveredAtUtc").GetDateTime());

        var text = file.GetRawText();
        foreach (var hidden in new[]
                 {
                     "secret", "push.example", "/srv/", "provider-x", "source-id", "file-hash", "bob@test.local", "Bob wrote", "Bob played",
                     "Bob song 1", "Alice removed", "-token", "Bob now",
                 })
            Assert.DoesNotContain(hidden, text, StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task A_request_says_what_should_happen_when_its_song_arrives()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1);
        await using (var db = pg.NewContext())
        {
            var request = await db.WishlistItems.IgnoreQueryFilters().SingleAsync(w => w.Title == "Alice wish");
            request.LikeOnArrivalAtUtc = When;
            var hers = await db.Playlists.IgnoreQueryFilters().SingleAsync(p => p.Name == "Alice list");
            var noLongerShared = new Playlist { OwnerUserId = Bob.Id, Name = "Bob private", CreatedAtUtc = When, UpdatedAtUtc = When };
            db.Playlists.Add(noLongerShared);
            await db.SaveChangesAsync();
            foreach (var playlist in new[] { hers, noLongerShared })
                db.WishlistItemPlaylists.Add(new WishlistItemPlaylist { WishlistItemId = request.Id, PlaylistId = playlist.Id, AddedAtUtc = When });
            await db.SaveChangesAsync();
        }

        var file = (await SendAsync(pg, Alice)).Body!.Value;

        var exported = Assert.Single(file.GetProperty("requests").EnumerateArray());
        Assert.Equal(When, exported.GetProperty("likeOnArrivalAtUtc").GetDateTime());
        Assert.Equal("Alice list", Assert.Single(exported.GetProperty("playlistsOnArrival").EnumerateArray()).GetString());
    }

    [PostgresFact]
    public async Task A_library_of_several_pages_comes_out_whole_and_in_order()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1203);

        var file = (await SendAsync(pg, Alice)).Body!.Value;

        Assert.Equal(Enumerable.Range(0, 1203).Select(i => $"Alice song {i}"), Texts(file, "songs", "title"));
        Assert.Equal(
            Enumerable.Range(0, 1203).Reverse().Select(i => $"Alice song {i}"),
            Texts(file.GetProperty("playlists")[0], "songs", "title"));
    }

    [PostgresFact]
    public async Task A_synced_playlist_lists_its_own_tracks_then_the_songs_added_to_it()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1);
        await using (var db = pg.NewContext())
        {
            var source = new WishlistSource
            {
                OwnerUserId = Alice.Id, SourceType = WishlistSourceType.Playlist, Name = "Synced", CreatedAtUtc = When, TracksRecordedAtUtc = When,
            };
            db.WishlistSourceTracks.AddRange(new[] { "Second", "First" }.Select((title, i) => new WishlistSourceTrack
            {
                WishlistSource = source,
                Position = 1 - i,
                WishlistItem = new WishlistItem { OwnerUserId = Alice.Id, Title = title, Artist = "Artist", CreatedAtUtc = When, UpdatedAtUtc = When },
            }));
            db.Playlists.Add(new Playlist
            {
                OwnerUserId = Alice.Id, Name = "Synced", WishlistSource = source, CreatedAtUtc = When, UpdatedAtUtc = When,
                Entries = [new PlaylistEntry { SongId = db.Songs.IgnoreQueryFilters().First(s => s.Title == "Alice song 0").Id, AddedAtUtc = When }],
            });
            await db.SaveChangesAsync();
        }

        var file = (await SendAsync(pg, Alice)).Body!.Value;

        var synced = file.GetProperty("playlists").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "Synced");
        Assert.Equal(["First", "Second", "Alice song 0"], Texts(synced, "songs", "title"));
    }

    [PostgresTheory]
    [InlineData(WishlistSourceType.Playlist, new[] { "First", "Second", "Undated" })]
    [InlineData(WishlistSourceType.LikedSongs, new[] { "Second", "First", "Undated" })]
    public async Task A_playlist_synced_before_its_tracks_were_recorded_lists_what_it_brought_in(WishlistSourceType type, string[] expected)
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1);
        await using (var db = pg.NewContext())
        {
            var source = new WishlistSource { OwnerUserId = Alice.Id, SourceType = type, Name = "Synced", CreatedAtUtc = When };
            db.WishlistItems.AddRange(new[] { ("Undated", (int?)null), ("Second", 2), ("First", 1) }.Select(track => new WishlistItem
            {
                OwnerUserId = Alice.Id, WishlistSource = source, Title = track.Item1, Artist = "Artist",
                SpotifyAddedAtUtc = track.Item2 is { } day ? When.AddDays(day) : null, CreatedAtUtc = When, UpdatedAtUtc = When,
            }));
            db.Playlists.Add(new Playlist { OwnerUserId = Alice.Id, Name = "Synced", WishlistSource = source, CreatedAtUtc = When, UpdatedAtUtc = When });
            await db.SaveChangesAsync();
        }

        var file = (await SendAsync(pg, Alice)).Body!.Value;

        var synced = file.GetProperty("playlists").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "Synced");
        Assert.Equal(expected, Texts(synced, "songs", "title"));
    }

    [PostgresFact]
    public async Task A_song_that_is_no_longer_shared_is_in_no_list()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1);
        await using (var db = pg.NewContext())
        {
            var shared = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Title == "Bob song 0");
            db.PlaylistEntries.Add(new PlaylistEntry
            {
                PlaylistId = db.Playlists.IgnoreQueryFilters().Single(p => p.OwnerUserId == Alice.Id).Id,
                SongId = shared.Id, Position = 9, AddedAtUtc = When,
            });
            db.PlaybackSessions.IgnoreQueryFilters().Single(p => p.OwnerUserId == Alice.Id).QueueJson = $"[{shared.Id}]";
            await db.SaveChangesAsync();
        }
        Assert.Equal((1, 2, 1), await CountsAsync());

        await using (var db = pg.NewContext())
        {
            await db.LibraryShareGrants.IgnoreQueryFilters().Where(g => g.OwnerUserId == Bob.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(g => g.RevokedAtUtc, When));
            await db.Songs.IgnoreQueryFilters().Where(s => s.Title == "Bob song 0")
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Title, "Renamed since"));
        }

        Assert.Equal((0, 1, 0), await CountsAsync());

        async Task<(int Liked, int Listed, int Queued)> CountsAsync()
        {
            var file = (await SendAsync(pg, Alice)).Body!.Value;
            Assert.DoesNotContain("Renamed since", file.GetRawText());
            return (file.GetProperty("sharedSongs").GetArrayLength(),
                file.GetProperty("playlists")[0].GetProperty("songs").GetArrayLength(),
                file.GetProperty("queue").GetProperty("songs").GetArrayLength());
        }
    }

    [PostgresFact]
    public async Task The_demo_a_disabled_account_and_a_caller_with_no_session_get_nothing()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1);
        await using (var db = pg.NewContext())
        {
            db.Users.Single(u => u.Id == Bob.Id).IsDisabled = true;
            await db.SaveChangesAsync();
        }

        var demo = await SendAsync(pg, TestCurrentUserAccessor.DemoUser);
        var disabled = await SendAsync(pg, Bob);
        await using var context = pg.NewContext();
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        var anonymous = await DataExportEndpoints.Export(
            new TestCurrentUserAccessor(), context,
            new LibraryScopeResolver(new TestCurrentUserAccessor(), new SharedLibraryGrantResolver()), TimeProvider.System, http, CancellationToken.None);

        Assert.Equal((StatusCodes.Status403Forbidden, "demo_read_only"), (demo.Status, demo.Error));
        Assert.Equal((StatusCodes.Status403Forbidden, "user_unavailable"), (disabled.Status, disabled.Error));
        Assert.Equal(StatusCodes.Status401Unauthorized, Assert.IsAssignableFrom<IStatusCodeHttpResult>(anonymous).StatusCode);
    }

    [PostgresFact]
    public async Task Multi_page_messages_sent_resolve_recipients_and_exclude_share_opened_and_other_tenants()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1);
        var carol = TestChat.Member(Guid.NewGuid(), "Carol");

        await using (var db = pg.NewContext())
        {
            db.Users.Add(TestChat.UserRow(carol.Id, carol.Email, carol.Role, carol.DisplayName));
            var bobConv = await db.ChatConversations.SingleAsync();
            var carolConv = new ChatConversation
            {
                Id = Guid.NewGuid(),
                DirectKey = ChatConversation.DirectKeyFor(Alice.Id, carol.Id),
                CreatedAtUtc = When,
                LastMessageAtUtc = When,
            };
            db.ChatConversations.Add(carolConv);
            db.ChatParticipants.AddRange(
                new ChatParticipant { ConversationId = carolConv.Id, UserId = Alice.Id, JoinedAtUtc = When },
                new ChatParticipant { ConversationId = carolConv.Id, UserId = carol.Id, JoinedAtUtc = When });
            await db.SaveChangesAsync();

            for (var i = 0; i < 620; i++)
            {
                db.ChatMessages.Add(new ChatMessage
                {
                    ConversationId = i % 2 == 0 ? bobConv.Id : carolConv.Id,
                    SenderUserId = Alice.Id,
                    Kind = ChatMessageKind.Text,
                    Text = $"Alice page msg {i}",
                    CreatedAtUtc = When.AddSeconds(i + 1),
                });
            }
            db.ChatMessages.Add(new ChatMessage
            {
                ConversationId = bobConv.Id,
                SenderUserId = Alice.Id,
                Kind = ChatMessageKind.ShareOpened,
                Text = "should-not-appear",
                CreatedAtUtc = When.AddHours(1),
            });
            for (var i = 0; i < 200; i++)
            {
                db.ChatMessages.Add(new ChatMessage
                {
                    ConversationId = bobConv.Id,
                    SenderUserId = Bob.Id,
                    Kind = ChatMessageKind.Text,
                    Text = $"Bob extra {i}",
                    CreatedAtUtc = When.AddSeconds(i + 1),
                });
            }
            await db.SaveChangesAsync();
        }

        var file = (await SendAsync(pg, Alice)).Body!.Value;
        var messages = file.GetProperty("messagesSent").EnumerateArray().ToList();

        // 1 seeded message + 620 added messages (ShareOpened and Bob's messages excluded).
        Assert.Equal(621, messages.Count);
        Assert.Equal("Alice wrote", messages[0].GetProperty("text").GetString());
        Assert.Equal("Bob", Assert.Single(messages[0].GetProperty("to").EnumerateArray()).GetString());
        for (var i = 0; i < 620; i++)
        {
            var msg = messages[i + 1];
            Assert.Equal($"Alice page msg {i}", msg.GetProperty("text").GetString());
            Assert.Equal(i % 2 == 0 ? "Bob" : "Carol", Assert.Single(msg.GetProperty("to").EnumerateArray()).GetString());
        }
        Assert.DoesNotContain("should-not-appear", file.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Bob extra", file.GetRawText(), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Multi_page_share_links_aggregate_view_and_play_counts_across_pages()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 2);

        await using (var db = pg.NewContext())
        {
            var aliceSong = await db.Songs.IgnoreQueryFilters().FirstAsync(s => s.OwnerUserId == Alice.Id && s.DeletedAtUtc == null);
            for (var i = 0; i < 540; i++)
            {
                var share = new SongShare
                {
                    OwnerUserId = Alice.Id,
                    SongId = aliceSong.Id,
                    Token = $"multi-share-{i:D4}",
                    CreatedAtUtc = When.AddMinutes(i),
                };
                db.SongShares.Add(share);
                var views = i % 4;
                var plays = i % 3;
                for (var v = 0; v < views; v++)
                    db.ShareVisits.Add(new ShareVisit { Share = share, OwnerUserId = Alice.Id, Kind = ShareVisitKind.View, OccurredAtUtc = When, VisitorKey = $"v-{v}" });
                for (var p = 0; p < plays; p++)
                    db.ShareVisits.Add(new ShareVisit { Share = share, OwnerUserId = Alice.Id, Kind = ShareVisitKind.Play, OccurredAtUtc = When, VisitorKey = $"p-{p}" });
            }
            await db.SaveChangesAsync();
        }

        var file = (await SendAsync(pg, Alice)).Body!.Value;
        var links = file.GetProperty("shareLinks").EnumerateArray().ToList();

        Assert.Equal(541, links.Count);
        Assert.Equal((2, 1), (links[0].GetProperty("opened").GetInt32(), links[0].GetProperty("played").GetInt32()));
        for (var i = 0; i < 540; i++)
        {
            var link = links[i + 1];
            Assert.Equal((i % 4, i % 3), (link.GetProperty("opened").GetInt32(), link.GetProperty("played").GetInt32()));
        }
    }

    [PostgresTheory]
    [InlineData(WishlistSourceType.Playlist)]
    [InlineData(WishlistSourceType.LikedSongs)]
    public async Task Multi_page_legacy_playlist_preserves_exact_order_across_non_null_ties_and_null_timestamps(WishlistSourceType type)
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 1);

        var expected = new List<(string Title, DateTime? AddedAt, int Seq)>();
        await using (var db = pg.NewContext())
        {
            var source = new WishlistSource { OwnerUserId = Alice.Id, SourceType = type, Name = "LegacyMulti", CreatedAtUtc = When };
            db.WishlistSources.Add(source);
            db.Playlists.Add(new Playlist { OwnerUserId = Alice.Id, Name = "LegacyMulti", WishlistSource = source, CreatedAtUtc = When, UpdatedAtUtc = When });

            // 480 dated items (with duplicate timestamps every 3 items) + 600 undated items
            // so both the non-null -> null boundary and a full page of nulls are exercised.
            for (var i = 0; i < 480; i++)
            {
                var addedAt = When.AddMinutes(i / 3);
                var title = $"Dated-{i:D4}";
                db.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = Alice.Id,
                    WishlistSource = source,
                    Title = title,
                    Artist = "Artist",
                    SpotifyAddedAtUtc = addedAt,
                    CreatedAtUtc = When,
                    UpdatedAtUtc = When,
                });
                expected.Add((title, addedAt, i));
            }
            for (var i = 0; i < 600; i++)
            {
                var title = $"Undated-{i:D4}";
                db.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = Alice.Id,
                    WishlistSource = source,
                    Title = title,
                    Artist = "Artist",
                    SpotifyAddedAtUtc = null,
                    CreatedAtUtc = When,
                    UpdatedAtUtc = When,
                });
                expected.Add((title, null, 480 + i));
            }
            await db.SaveChangesAsync();
        }

        var orderedExpected = type == WishlistSourceType.LikedSongs
            ? expected.OrderByDescending(x => x.AddedAt ?? DateTime.MinValue).ThenBy(x => x.Seq).Select(x => x.Title).ToArray()
            : expected.OrderBy(x => x.AddedAt ?? DateTime.MaxValue).ThenBy(x => x.Seq).Select(x => x.Title).ToArray();

        var file = (await SendAsync(pg, Alice)).Body!.Value;
        var legacy = file.GetProperty("playlists").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "LegacyMulti");
        Assert.Equal(orderedExpected, Texts(legacy, "songs", "title"));
    }

    [PostgresFact]
    public async Task Fifty_plus_playlists_stream_in_exact_order_even_when_source_ids_differ_from_playlist_order()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 10);

        await using (var db = pg.NewContext())
        {
            var songs = await db.Songs.IgnoreQueryFilters()
                .Where(s => s.OwnerUserId == Alice.Id && s.DeletedAtUtc == null)
                .OrderBy(s => s.Id)
                .ToListAsync();

            // Create 20 sources first, then attach them in reverse order so WishlistSourceId order != Playlist.Id order.
            var sources = new List<WishlistSource>();
            for (var i = 0; i < 20; i++)
            {
                var src = new WishlistSource
                {
                    OwnerUserId = Alice.Id,
                    SourceType = WishlistSourceType.Playlist,
                    Name = $"RevSource {i}",
                    CreatedAtUtc = When,
                    TracksRecordedAtUtc = When,
                };
                db.WishlistSources.Add(src);
                db.WishlistSourceTracks.AddRange(
                    new WishlistSourceTrack
                    {
                        WishlistSource = src,
                        Position = 1,
                        WishlistItem = new WishlistItem { OwnerUserId = Alice.Id, Title = $"S{i}-B", Artist = "A", CreatedAtUtc = When, UpdatedAtUtc = When },
                    },
                    new WishlistSourceTrack
                    {
                        WishlistSource = src,
                        Position = 0,
                        WishlistItem = new WishlistItem { OwnerUserId = Alice.Id, Title = $"S{i}-A", Artist = "A", CreatedAtUtc = When, UpdatedAtUtc = When },
                    });
                sources.Add(src);
            }
            await db.SaveChangesAsync();

            // 55 total added playlists (crossing PlaylistBatchSize = 50): 20 reversed synced + 35 native (some empty).
            for (var i = 0; i < 20; i++)
            {
                var srcIndex = 19 - i;
                db.Playlists.Add(new Playlist
                {
                    OwnerUserId = Alice.Id,
                    Name = $"SyncedRev-{i:D2}",
                    WishlistSourceId = sources[srcIndex].Id,
                    CreatedAtUtc = When,
                    UpdatedAtUtc = When,
                    Entries = [new PlaylistEntry { SongId = songs[i % songs.Count].Id, Position = 0, AddedAtUtc = When }],
                });
            }
            for (var i = 0; i < 35; i++)
            {
                var pl = new Playlist
                {
                    OwnerUserId = Alice.Id,
                    Name = $"Native-{i:D2}",
                    CreatedAtUtc = When,
                    UpdatedAtUtc = When,
                };
                if (i % 5 != 0)
                {
                    pl.Entries.Add(new PlaylistEntry { SongId = songs[(i + 1) % songs.Count].Id, Position = 2, AddedAtUtc = When });
                    pl.Entries.Add(new PlaylistEntry { SongId = songs[i % songs.Count].Id, Position = 1, AddedAtUtc = When });
                }
                db.Playlists.Add(pl);
            }
            await db.SaveChangesAsync();
        }

        var file = (await SendAsync(pg, Alice)).Body!.Value;
        var playlists = file.GetProperty("playlists").EnumerateArray().ToList();

        Assert.Equal(56, playlists.Count); // 1 seeded + 55 added
        for (var i = 0; i < 20; i++)
        {
            var srcIndex = 19 - i;
            var pl = playlists[i + 1];
            Assert.Equal($"SyncedRev-{i:D2}", pl.GetProperty("name").GetString());
            Assert.Equal([$"S{srcIndex}-A", $"S{srcIndex}-B", $"Alice song {i % 10}"], Texts(pl, "songs", "title"));
        }
        for (var i = 0; i < 35; i++)
        {
            var pl = playlists[21 + i];
            Assert.Equal($"Native-{i:D2}", pl.GetProperty("name").GetString());
            if (i % 5 == 0)
                Assert.Empty(Texts(pl, "songs", "title"));
            else
                Assert.Equal([$"Alice song {i % 10}", $"Alice song {(i + 1) % 10}"], Texts(pl, "songs", "title"));
        }
    }

    [PostgresFact]
    public async Task Export_uses_bounded_queries_without_correlated_subqueries_and_uses_export_indexes()
    {
        await using var pg = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(pg, songs: 20);

        await using (var db = pg.NewContext())
        {
            var songs = await db.Songs.IgnoreQueryFilters()
                .Where(s => s.OwnerUserId == Alice.Id && s.DeletedAtUtc == null)
                .ToListAsync();
            var otherUsers = Enumerable.Range(0, 3)
                .Select(i => TestChat.Member(Guid.NewGuid(), $"Tenant{i}"))
                .ToArray();
            foreach (var u in otherUsers)
                db.Users.Add(TestChat.UserRow(u.Id, u.Email, u.Role, u.DisplayName));
            await db.SaveChangesAsync();

            // 50 additional playlists (25 native, 24 recorded synced, 1 legacy synced with 600 items)
            for (var p = 0; p < 25; p++)
            {
                db.Playlists.Add(new Playlist
                {
                    OwnerUserId = Alice.Id,
                    Name = $"BatchNative {p}",
                    CreatedAtUtc = When,
                    UpdatedAtUtc = When,
                    Entries = [new PlaylistEntry { SongId = songs[p % songs.Count].Id, Position = 0, AddedAtUtc = When }],
                });
            }
            for (var p = 0; p < 24; p++)
            {
                var src = new WishlistSource
                {
                    OwnerUserId = Alice.Id,
                    SourceType = WishlistSourceType.Playlist,
                    Name = $"BatchSynced {p}",
                    CreatedAtUtc = When,
                    TracksRecordedAtUtc = When,
                };
                db.WishlistSources.Add(src);
                db.WishlistSourceTracks.Add(new WishlistSourceTrack
                {
                    WishlistSource = src,
                    Position = 0,
                    WishlistItem = new WishlistItem { OwnerUserId = Alice.Id, Title = $"ST-{p}", Artist = "A", CreatedAtUtc = When, UpdatedAtUtc = When },
                });
                db.Playlists.Add(new Playlist { OwnerUserId = Alice.Id, Name = $"BatchSynced {p}", WishlistSource = src, CreatedAtUtc = When, UpdatedAtUtc = When });
            }
            var legacySource = new WishlistSource { OwnerUserId = Alice.Id, SourceType = WishlistSourceType.LikedSongs, Name = "BatchLegacy", CreatedAtUtc = When };
            db.WishlistSources.Add(legacySource);
            db.Playlists.Add(new Playlist { OwnerUserId = Alice.Id, Name = "BatchLegacy", WishlistSource = legacySource, CreatedAtUtc = When, UpdatedAtUtc = When });
            for (var i = 0; i < 600; i++)
            {
                db.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = Alice.Id,
                    WishlistSource = legacySource,
                    Title = $"LegacyItem {i}",
                    Artist = "A",
                    SpotifyAddedAtUtc = i % 10 == 0 ? null : When.AddMinutes(i),
                    CreatedAtUtc = When,
                    UpdatedAtUtc = When,
                });
            }
            for (var i = 0; i < 2000; i++)
            {
                db.WishlistItems.Add(new WishlistItem
                {
                    OwnerUserId = otherUsers[i % otherUsers.Length].Id,
                    Title = $"NoiseWish {i}",
                    Artist = "A",
                    CreatedAtUtc = When,
                    UpdatedAtUtc = When,
                });
            }

            // 500 share links
            for (var i = 0; i < 500; i++)
            {
                var share = new SongShare { OwnerUserId = Alice.Id, SongId = songs[i % songs.Count].Id, Token = $"reg-tok-{i:D4}", CreatedAtUtc = When };
                db.SongShares.Add(share);
                db.ShareVisits.Add(new ShareVisit { Share = share, OwnerUserId = Alice.Id, Kind = ShareVisitKind.View, OccurredAtUtc = When, VisitorKey = "v" });
            }

            // Multi-tenant ChatMessages (600 Alice + 4,000 other tenants)
            var conv = await db.ChatConversations.SingleAsync();
            for (var i = 0; i < 600; i++)
                db.ChatMessages.Add(new ChatMessage { ConversationId = conv.Id, SenderUserId = Alice.Id, Text = $"RegMsg {i}", CreatedAtUtc = When.AddSeconds(i) });
            var otherConv = new ChatConversation
            {
                Id = Guid.NewGuid(),
                DirectKey = ChatConversation.DirectKeyFor(otherUsers[0].Id, otherUsers[1].Id),
                CreatedAtUtc = When,
                LastMessageAtUtc = When,
            };
            db.ChatConversations.Add(otherConv);
            for (var i = 0; i < 4000; i++)
                db.ChatMessages.Add(new ChatMessage { ConversationId = otherConv.Id, SenderUserId = otherUsers[i % 2].Id, Text = $"OtherMsg {i}", CreatedAtUtc = When.AddSeconds(i) });

            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""ANALYZE "ChatMessages", "WishlistItems", "SongShares", "ShareVisits", "Playlists", "PlaylistEntries", "WishlistSourceTracks";""");
        }

        var recorder = new SqlAndExplainRecorder();
        var outcome = await SendAsync(pg, Alice, recorder);

        Assert.Equal(StatusCodes.Status200OK, outcome.Status);
        // Bounded query count for 51 playlists, 501 share links, and 601 messages (was 128+ with per-playlist N+1).
        Assert.True(recorder.Commands.Count <= 45, $"Expected <= 45 SQL commands, got {recorder.Commands.Count}.");

        // No correlated ShareVisits subqueries inside SongShares queries.
        var shareQueries = recorder.Commands.Where(sql => sql.Contains("FROM \"SongShares\"", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(shareQueries);
        Assert.All(shareQueries, sql => Assert.DoesNotContain("\"ShareVisits\"", sql, StringComparison.Ordinal));

        // No correlated ChatParticipants subqueries inside ChatMessages queries.
        var chatQueries = recorder.Commands.Where(sql => sql.Contains("FROM \"ChatMessages\"", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(chatQueries);
        Assert.All(chatQueries, sql => Assert.DoesNotContain("\"ChatParticipants\"", sql, StringComparison.Ordinal));

        // No OFFSET pagination in legacy WishlistItems source queries.
        var legacyQueries = recorder.Commands.Where(sql =>
            sql.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
            && sql.Contains("\"SpotifyAddedAtUtc\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, legacyQueries.Count);
        Assert.All(legacyQueries, sql => Assert.DoesNotContain("OFFSET", sql, StringComparison.OrdinalIgnoreCase));

        // EXPLAIN (ANALYZE, BUFFERS) confirms index scans (no Seq Scan) on ChatMessages and legacy WishlistItems.
        var chatPlan = Assert.Single(recorder.Explains.Where(e => e.Sql.Contains("FROM \"ChatMessages\"", StringComparison.Ordinal)).Take(1)).Plan;
        Assert.Contains("IX_ChatMessages_SenderUserId_Id", chatPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on \"ChatMessages\"", chatPlan, StringComparison.Ordinal);

        var legacyPlan = Assert.Single(recorder.Explains.Where(e =>
            e.Sql.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
            && e.Sql.Contains("\"SpotifyAddedAtUtc\"", StringComparison.Ordinal)).Take(1)).Plan;
        Assert.Contains("Index", legacyPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on \"WishlistItems\"", legacyPlan, StringComparison.Ordinal);
    }

    private sealed class SqlAndExplainRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public List<(string Sql, string Plan)> Explains { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            if (command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && (command.CommandText.Contains("FROM \"ChatMessages\"", StringComparison.Ordinal)
                    || (command.CommandText.Contains("FROM \"WishlistItems\"", StringComparison.Ordinal)
                        && command.CommandText.Contains("\"SpotifyAddedAtUtc\"", StringComparison.Ordinal)))
                && command.Connection is NpgsqlConnection conn)
            {
                await using var explainCmd = conn.CreateCommand();
                explainCmd.Transaction = command.Transaction as NpgsqlTransaction;
                explainCmd.CommandText = "EXPLAIN (ANALYZE, BUFFERS, FORMAT TEXT) " + command.CommandText;
                foreach (NpgsqlParameter p in command.Parameters)
                    explainCmd.Parameters.Add(p.Clone());
                var lines = new List<string>();
                await using var reader = await explainCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    lines.Add(reader.GetString(0));
                Explains.Add((command.CommandText, string.Join('\n', lines)));
            }
            return result;
        }
    }

    private static Task<RouteOutcome> SendAsync(PostgresTestDatabase pg, CurrentUser caller, params IInterceptor[] interceptors) =>
        RouteHarness.SendAsync(caller, "GET", DataExportEndpoints.Path, services =>
        {
            services.AddSingleton(_ => pg.NewContextFor(caller, interceptors));
            services.AddSingleton<ISharedLibraryGrantResolver, SharedLibraryGrantResolver>();
            services.AddSingleton<ILibraryScopeResolver, LibraryScopeResolver>();
        });

    private static string[] Texts(JsonElement parent, string list, string property) =>
        [.. parent.GetProperty(list).EnumerateArray().Select(row => row.GetProperty(property).GetString()!)];

    private static async Task SeedAsync(PostgresTestDatabase pg, int songs)
    {
        await using var db = pg.NewContext();
        foreach (var person in new[] { Alice, Bob })
            db.Users.Add(TestChat.UserRow(person.Id, person.Email, person.Role, person.DisplayName));
        await db.SaveChangesAsync();

        var conversation = new ChatConversation
        {
            Id = Guid.NewGuid(), DirectKey = ChatConversation.DirectKeyFor(Alice.Id, Bob.Id), CreatedAtUtc = When, LastMessageAtUtc = When,
        };
        db.ChatConversations.Add(conversation);
        SongMetadata? bobsFirst = null;
        foreach (var (person, other) in new[] { (Bob, Alice), (Alice, Bob) })
        {
            var name = person.DisplayName!;
            var library = Enumerable.Range(0, person == Alice ? songs : 2).Select(i => Song(person.Id, $"{name} song {i}")).ToList();
            library[0].PlayCount = 3;
            library[0].LikedAtUtc = When;
            var removed = Song(person.Id, $"{name} removed");
            removed.DeletedAtUtc = When;
            db.Songs.AddRange([.. library, removed]);
            await db.SaveChangesAsync();
            bobsFirst ??= library[0];

            db.ListeningEvents.Add(new ListeningEvent { UserId = person.Id, SongId = library[0].Id, PlayedAtUtc = When, Title = $"{name} played" });
            db.SongSkips.Add(new SongSkip
            {
                UserId = person.Id, ClientId = Guid.NewGuid(), SongId = library[0].Id, SkippedAtUtc = When, Title = $"{name} skipped",
            });
            db.Playlists.Add(new Playlist
            {
                OwnerUserId = person.Id,
                Name = $"{name} list",
                ExportFilePath = "/srv/lists/a.m3u",
                CreatedAtUtc = When,
                UpdatedAtUtc = When,
                Entries = [.. library.Append(removed).Select((s, i) => new PlaylistEntry { SongId = s.Id, Position = library.Count - i, AddedAtUtc = When })],
            });
            db.WishlistItems.Add(new WishlistItem
            {
                OwnerUserId = person.Id, Title = $"{name} wish", Artist = "Artist", CreatedAtUtc = When, UpdatedAtUtc = When,
                DownloadProvider = "provider-x", DownloadedSourceId = "source-id", DownloadedFilePath = "/srv/in/a.flac", LastError = "secret",
            });
            db.SongReports.Add(new SongReport
            {
                OwnerUserId = person.Id, SongId = library[0].Id, Note = $"{name} report", FileName = "secret.flac",
                DownloadProvider = "provider-x", DownloadedSourceId = "source-id", CreatedAtUtc = When,
            });
            var share = new SongShare
            {
                OwnerUserId = person.Id, SongId = library[0].Id, Token = $"{name.ToLowerInvariant()}-token", CreatedAtUtc = When,
            };
            db.ShareVisits.AddRange(new[] { ShareVisitKind.View, ShareVisitKind.View, ShareVisitKind.Play }.Select(kind => new ShareVisit
            {
                Share = share, OwnerUserId = person.Id, Kind = kind, OccurredAtUtc = When, VisitorKey = "secret",
            }));
            db.PlaybackSessions.Add(new PlaybackSession
            {
                OwnerUserId = person.Id, SongId = library[0].Id, Title = $"{name} now", UpdatedAtUtc = When,
                QueueJson = JsonSerializer.Serialize(library.Take(2).Reverse().Select(s => s.Id)),
            });
            db.LibraryShareGrants.Add(new LibraryShareGrant
            {
                OwnerUserId = person.Id, GranteeUserId = other.Id, Scope = ShareGrantScope.Library, CreatedAtUtc = When,
            });
            db.UserScrobbleSettings.Add(new UserScrobbleSettings
            {
                OwnerUserId = person.Id, LastFmUsername = $"{name.ToLowerInvariant()}-fm", LastFmSessionKey = "secret", ListenBrainzToken = "secret",
            });
            db.WebPushSubscriptions.Add(new WebPushSubscription
            {
                UserId = person.Id, Endpoint = $"https://push.example/secret-{name}", P256dh = "secret", Auth = "secret", CreatedAtUtc = When,
            });
            db.ApnsDevices.Add(new ApnsDevice { UserId = person.Id, Token = $"secret-{name}", CreatedAtUtc = When, LastDeliveredAtUtc = When });
            db.SpotifySettings.Add(new SpotifySettings
            {
                OwnerUserId = person.Id, ClientId = "secret", ClientSecret = "secret", AccessToken = "secret", RefreshToken = "secret",
            });
            db.ChatParticipants.Add(new ChatParticipant { ConversationId = conversation.Id, UserId = person.Id, JoinedAtUtc = When });
            db.ChatMessages.Add(new ChatMessage
            {
                ConversationId = conversation.Id, SenderUserId = person.Id, Text = $"{name} wrote", Share = share, CreatedAtUtc = When,
            });
        }
        db.UserSongStates.Add(new UserSongState { UserId = Alice.Id, SongId = bobsFirst!.Id, LikedAtUtc = When, PlayCount = 1 });
        await db.SaveChangesAsync();
    }

    private static SongMetadata Song(Guid owner, string title) => new()
    {
        OwnerUserId = owner,
        Title = title,
        Artist = "Artist",
        Album = "Album",
        SourcePath = $"/srv/music/{owner:N}/{title}.flac",
        FileName = $"{title}.flac",
        Extension = ".flac",
        FileSizeBytes = 1,
        LastModifiedUtc = When,
        IndexedAtUtc = When,
        LibraryBuildStatus = LibraryBuildStatus.Done,
    };
}
