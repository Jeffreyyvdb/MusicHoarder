using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Tests.Auth;
using MusicHoarder.Api.Tests.Chat;
using MusicHoarder.Api.Tests.Persistence;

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

    private static Task<RouteOutcome> SendAsync(PostgresTestDatabase pg, CurrentUser caller) =>
        RouteHarness.SendAsync(caller, "GET", DataExportEndpoints.Path, services =>
        {
            services.AddSingleton(_ => pg.NewContextFor(caller));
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
