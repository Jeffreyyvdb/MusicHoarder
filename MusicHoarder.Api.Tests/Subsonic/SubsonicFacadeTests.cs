using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Audio;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Navidrome;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Playlists;
using MusicHoarder.Api.Scrobbling;
using MusicHoarder.Api.Sharing;
using MusicHoarder.Api.Spotify;
using MusicHoarder.Api.Subsonic;
using MusicHoarder.Api.Sync;

namespace MusicHoarder.Api.Tests.Subsonic;

public sealed class SubsonicFacadeTests : IAsyncLifetime
{
    private static readonly XNamespace SubsonicNs = SubsonicResponseWriter.XmlNs;

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"mh-subsonic-tests-{Guid.NewGuid():N}");
    private readonly string _dbName = $"subsonic-test-{Guid.NewGuid():N}";
    private readonly TestSecretProtector _protector = new();
    private readonly FakeTranscodeCache _transcodeCache = new();
    private readonly FakeCoverArtResolver _coverResolver = new();
    private readonly FakeCoverThumbnailService _thumbnailService = new();
    private readonly MutableTestAuthHeader _authOverride = new();

    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private User _owner = null!;
    private User _member = null!;
    private User _memberNoListen = null!;
    private User _demo = null!;

    private SongMetadata _ownerSharedSong = null!;
    private SongMetadata _ownerPrivateSong = null!;
    private SongMetadata _memberOwnSong = null!;

    private string _audioFilePath = null!;
    private string _transcodedFilePath = null!;
    private string _coverFilePath = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _audioFilePath = Path.Combine(_tempDir, "shared-track.flac");
        await File.WriteAllBytesAsync(_audioFilePath, "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"u8.ToArray());

        _transcodedFilePath = Path.Combine(_tempDir, "transcoded.mp3");
        await File.WriteAllBytesAsync(_transcodedFilePath, "TRANSCODED-MP3-PAYLOAD"u8.ToArray());
        _transcodeCache.OutputPath = _transcodedFilePath;

        _coverFilePath = Path.Combine(_tempDir, "cover.png");
        await File.WriteAllBytesAsync(_coverFilePath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02]);
        _coverResolver.FilePath = _coverFilePath;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserAccessor, HttpContextCurrentUserAccessor>();
        builder.Services.AddSingleton<ISecretColumnProtector>(_protector);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped(sp =>
        {
            var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
                .UseInMemoryDatabase(_dbName)
                .Options;
            return new MusicHoarderDbContext(
                options,
                sp.GetRequiredService<ICurrentUserAccessor>(),
                sp.GetRequiredService<ISecretColumnProtector>());
        });

        builder.Services.AddScoped<ISharedLibraryGrantResolver, SharedLibraryGrantResolver>();
        builder.Services.AddScoped<ILibraryScopeResolver, LibraryScopeResolver>();
        builder.Services.AddScoped<ISubsonicTokenService, SubsonicTokenService>();
        builder.Services.AddScoped<SubsonicLibraryService>();
        builder.Services.AddSingleton<IOwnerLookupService>(new FixedOwnerLookup(WellKnownUsers.OwnerId));
        builder.Services.AddSingleton<IOptionsMonitor<MusicEnricherOptions>>(
            new MutableOptionsMonitor<MusicEnricherOptions>(new MusicEnricherOptions
            {
                DestinationDirectory = _tempDir,
                EnablePlaylistExport = false,
            }));
        builder.Services.AddSingleton<IPcmDecoder, NoopPcmDecoder>();
        builder.Services.AddSingleton<ITranscodeCacheService>(_transcodeCache);
        builder.Services.AddSingleton<ICoverArtResolver>(_coverResolver);
        builder.Services.AddSingleton<ICoverThumbnailService>(_thumbnailService);
        builder.Services.AddSingleton<ICoverResolutionCache, CoverResolutionCache>();
        builder.Services.AddSingleton<IPlaylistCoverStore, NoopPlaylistCoverStore>();
        builder.Services.AddSingleton<ILibraryPlaylistExporter, NoopPlaylistExporter>();
        builder.Services.AddSingleton<LibraryPlaylistExportQueue>();
        builder.Services.AddSingleton<INavidromeLikeEnqueuer, NoopNavidromeLikeEnqueuer>();
        builder.Services.AddSingleton<ITrackSyncEnqueuer, NoopTrackSyncEnqueuer>();
        builder.Services.AddSingleton<ISpotifyLikeMirrorTrigger, NoopSpotifyLikeMirrorTrigger>();
        builder.Services.AddSingleton<ScrobbleWakeSignal>();

        _app = builder.Build();

        // Simulate session cookie authentication when the test sets X-Test-User-Id header.
        _app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.TryGetValue("X-Test-User-Id", out var raw)
                && Guid.TryParse(raw.ToString(), out var userId)
                && _authOverride.Users.TryGetValue(userId, out var cu))
            {
                ctx.Items[HttpContextCurrentUserAccessor.HttpContextItemKey] = cu;
            }
            await next();
        });
        _app.UseMiddleware<RequireAuthMiddleware>();
        _app.UseMiddleware<DemoReadOnlyMiddleware>();
        _app.UseMiddleware<MemberWriteGuardMiddleware>();
        _app.MapSubsonicEndpoints();

        await _app.StartAsync();

        var address = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address) };

        await SeedAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private async Task SeedAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();

        _owner = new User
        {
            Id = WellKnownUsers.OwnerId,
            Email = "owner@test.local",
            EmailNormalized = User.Normalize("owner@test.local"),
            DisplayName = "Owner",
            Role = UserRole.Admin,
            Capabilities = CapabilityDefaults.All,
            PasswordHash = "pbkdf2:never-used-by-subsonic",
        };
        _member = new User
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Email = "member@test.local",
            EmailNormalized = User.Normalize("member@test.local"),
            DisplayName = "Member",
            Role = UserRole.Member,
            Capabilities = CapabilityDefaults.All,
        };
        _memberNoListen = new User
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Email = "restricted@test.local",
            EmailNormalized = User.Normalize("restricted@test.local"),
            DisplayName = "Restricted",
            Role = UserRole.Member,
            Capabilities = Capability.None,
        };
        _demo = new User
        {
            Id = WellKnownUsers.DemoId,
            Email = "demo@test.local",
            EmailNormalized = User.Normalize("demo@test.local"),
            DisplayName = "Demo",
            Role = UserRole.Demo,
            Capabilities = Capability.None,
        };

        db.Users.AddRange(_owner, _member, _memberNoListen, _demo);

        _authOverride.Register(_owner);
        _authOverride.Register(_member);
        _authOverride.Register(_memberNoListen);
        _authOverride.Register(_demo);

        var now = DateTime.UtcNow;
        _ownerSharedSong = new SongMetadata
        {
            OwnerUserId = _owner.Id,
            SourcePath = _audioFilePath,
            DestinationPath = _audioFilePath,
            FileName = "shared-track.flac",
            FileSizeBytes = 36,
            LastModifiedUtc = now.AddDays(-2),
            Title = "Shared Symphony",
            Artist = "Shared Artist",
            AlbumArtist = "Shared Artist",
            Album = "Shared Album",
            TrackNumber = 1,
            DiscNumber = 1,
            Year = 2024,
            Genre = "Electronic",
            DurationSeconds = 215,
            Bitrate = 950,
            Extension = ".flac",
            HasCoverArt = true,
            LibraryBuiltAtUtc = now.AddDays(-2),
            IndexedAtUtc = now.AddDays(-2),
            PlayCount = 3,
        };
        _ownerPrivateSong = new SongMetadata
        {
            OwnerUserId = _owner.Id,
            SourcePath = _audioFilePath + ".private",
            DestinationPath = _audioFilePath,
            FileName = "private-track.flac",
            FileSizeBytes = 36,
            LastModifiedUtc = now.AddDays(-1),
            Title = "Secret Vault Track",
            Artist = "Private Artist",
            AlbumArtist = "Private Artist",
            Album = "Private Album",
            TrackNumber = 1,
            DiscNumber = 1,
            Year = 2023,
            Genre = "Jazz",
            DurationSeconds = 180,
            Bitrate = 320,
            Extension = ".flac",
            HasCoverArt = true,
            LibraryBuiltAtUtc = now.AddDays(-1),
            IndexedAtUtc = now.AddDays(-1),
        };
        _memberOwnSong = new SongMetadata
        {
            OwnerUserId = _member.Id,
            SourcePath = _audioFilePath + ".member",
            DestinationPath = _audioFilePath,
            FileName = "member-track.mp3",
            FileSizeBytes = 36,
            LastModifiedUtc = now,
            Title = "Member Ballad",
            Artist = "Member Artist",
            AlbumArtist = "Member Artist",
            Album = "Member Album",
            TrackNumber = 1,
            DiscNumber = 1,
            Year = 2025,
            Genre = "Indie",
            DurationSeconds = 195,
            Bitrate = 320,
            Extension = ".mp3",
            HasCoverArt = true,
            LibraryBuiltAtUtc = now,
            IndexedAtUtc = now,
        };

        db.Songs.AddRange(_ownerSharedSong, _ownerPrivateSong, _memberOwnSong);
        await db.SaveChangesAsync();

        // Share ONLY "Shared Album" by "Shared Artist" from Owner to Member, Restricted Member, and Demo.
        db.LibraryShareGrants.AddRange(
            new LibraryShareGrant
            {
                OwnerUserId = _owner.Id,
                GranteeUserId = _member.Id,
                Scope = ShareGrantScope.Album,
                ArtistKey = "shared artist",
                AlbumKey = "shared album",
                CreatedAtUtc = now,
            },
            new LibraryShareGrant
            {
                OwnerUserId = _owner.Id,
                GranteeUserId = _memberNoListen.Id,
                Scope = ShareGrantScope.Album,
                ArtistKey = "shared artist",
                AlbumKey = "shared album",
                CreatedAtUtc = now,
            },
            new LibraryShareGrant
            {
                OwnerUserId = _owner.Id,
                GranteeUserId = _demo.Id,
                Scope = ShareGrantScope.Album,
                ArtistKey = "shared artist",
                AlbumKey = "shared album",
                CreatedAtUtc = now,
            });
        await db.SaveChangesAsync();
    }

    private async Task<string> IssueTokenAsync(User user)
    {
        using var scope = _app.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ISubsonicTokenService>();
        var issued = await tokenService.GenerateAsync(user.Id, user.Email, CancellationToken.None);
        return issued.Token;
    }

#pragma warning disable CA5351 // Subsonic 1.16.1 legacy auth requires MD5(password + salt)
    private static string Md5Hex(string input) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(input)));
#pragma warning restore CA5351

    private static string EncHex(string input) =>
        "enc:" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(input));

    private HttpRequestMessage AuthenticatedRequest(HttpMethod method, string path, Guid userId)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Add("X-Test-User-Id", userId.ToString());
        return req;
    }

    // -------------------------------------------------------------------------
    // 1. Token lifecycle, encryption at rest, and revocation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SubsonicToken_Lifecycle_EncryptsAtRest_AndRevocationImmediatelyBlocksRestAccess()
    {
        // Anonymous callers are refused with 401 on /api/auth/subsonic-token.
        var anonResp = await _client.GetAsync("/api/auth/subsonic-token");
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        // Demo user cannot generate or revoke tokens.
        using (var demoPost = AuthenticatedRequest(HttpMethod.Post, "/api/auth/subsonic-token", _demo.Id))
        {
            var demoResp = await _client.SendAsync(demoPost);
            Assert.Equal(HttpStatusCode.Forbidden, demoResp.StatusCode);
        }

        // Owner inspects metadata before generating: configured == false.
        using (var getBefore = AuthenticatedRequest(HttpMethod.Get, "/api/auth/subsonic-token", _owner.Id))
        {
            var resp = await _client.SendAsync(getBefore);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("configured").GetBoolean());
        }

        // Owner generates a token.
        string token;
        using (var post = AuthenticatedRequest(HttpMethod.Post, "/api/auth/subsonic-token", _owner.Id))
        {
            var resp = await _client.SendAsync(post);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            token = doc.RootElement.GetProperty("token").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(token));
            Assert.Equal(_owner.Email, doc.RootElement.GetProperty("username").GetString());
        }

        // Verify the token was encrypted via ISecretColumnProtector and never equals PasswordHash.
        Assert.Contains(_protector.ProtectedPlaintexts, p => p == token);
        Assert.NotEqual(_owner.PasswordHash, token);

        // Metadata endpoint never leaks the secret.
        using (var getAfter = AuthenticatedRequest(HttpMethod.Get, "/api/auth/subsonic-token", _owner.Id))
        {
            var resp = await _client.SendAsync(getAfter);
            var rawJson = await resp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.DoesNotContain(token, rawJson, StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(rawJson);
            Assert.True(doc.RootElement.GetProperty("configured").GetBoolean());
        }

        // Token works on /rest/ping.view.
        var okPing = await _client.GetAsync($"/rest/ping.view?apiKey={Uri.EscapeDataString(token)}&f=json");
        Assert.Equal(HttpStatusCode.OK, okPing.StatusCode);
        using (var doc = JsonDocument.Parse(await okPing.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        // Revoke token -> immediate Subsonic error 40.
        using (var del = AuthenticatedRequest(HttpMethod.Delete, "/api/auth/subsonic-token", _owner.Id))
        {
            var resp = await _client.SendAsync(del);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var revokedPing = await _client.GetAsync($"/rest/ping.view?apiKey={Uri.EscapeDataString(token)}&f=json");
        Assert.Equal(HttpStatusCode.OK, revokedPing.StatusCode);
        using (var doc = JsonDocument.Parse(await revokedPing.Content.ReadAsStringAsync()))
        {
            var sr = doc.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", sr.GetProperty("status").GetString());
            Assert.Equal(40, sr.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    // -------------------------------------------------------------------------
    // 2. Auth modes, GET/POST, .view/no-.view, XML/JSON envelopes
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RestAuth_SupportsMd5Salt_PlainAndEncPassword_ApiKey_AndPostFormBody()
    {
        var token = await IssueTokenAsync(_owner);
        var salt = "c19b2d";
        var md5Token = Md5Hex(token + salt);

        // 1. XML default envelope on /rest/ping.view with u+t+s
        var xmlResp = await _client.GetAsync(
            $"/rest/ping.view?u={Uri.EscapeDataString(_owner.Email)}&t={md5Token}&s={salt}&v=1.16.1&c=test");
        Assert.Equal(HttpStatusCode.OK, xmlResp.StatusCode);
        Assert.Contains("application/xml", xmlResp.Content.Headers.ContentType?.MediaType);
        var xdoc = XDocument.Parse(await xmlResp.Content.ReadAsStringAsync());
        Assert.Equal(SubsonicNs + "subsonic-response", xdoc.Root?.Name);
        Assert.Equal("ok", xdoc.Root?.Attribute("status")?.Value);
        Assert.Equal("true", xdoc.Root?.Attribute("openSubsonic")?.Value);

        // 2. JSON envelope on /rest/ping (without .view) with u+p plain
        var plainResp = await _client.GetAsync(
            $"/rest/ping?u={Uri.EscapeDataString(_owner.Email)}&p={Uri.EscapeDataString(token)}&f=json");
        Assert.Equal(HttpStatusCode.OK, plainResp.StatusCode);
        Assert.Contains("application/json", plainResp.Content.Headers.ContentType?.MediaType);
        using (var doc = JsonDocument.Parse(await plainResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        // 3. u+p=enc:<hex>
        var encResp = await _client.GetAsync(
            $"/rest/ping.view?u={Uri.EscapeDataString(_owner.Email)}&p={Uri.EscapeDataString(EncHex(token))}&f=json");
        Assert.Equal(HttpStatusCode.OK, encResp.StatusCode);
        using (var doc = JsonDocument.Parse(await encResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        // 4. POST with application/x-www-form-urlencoded body and apiKey
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["apiKey"] = token,
            ["f"] = "json",
            ["v"] = "1.16.1",
            ["c"] = "symfonium",
        });
        var postResp = await _client.PostAsync("/rest/ping.view", form);
        Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
        using (var doc = JsonDocument.Parse(await postResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        // 5. Wrong password / account PasswordHash rejected with HTTP 200 error code 40 (XML)
        var badResp = await _client.GetAsync(
            $"/rest/ping.view?u={Uri.EscapeDataString(_owner.Email)}&p={Uri.EscapeDataString(_owner.PasswordHash!)}");
        Assert.Equal(HttpStatusCode.OK, badResp.StatusCode);
        var badXml = XDocument.Parse(await badResp.Content.ReadAsStringAsync());
        Assert.Equal("failed", badXml.Root?.Attribute("status")?.Value);
        Assert.Equal("40", badXml.Root?.Element(SubsonicNs + "error")?.Attribute("code")?.Value);
    }

    // -------------------------------------------------------------------------
    // 3. System endpoints
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("jQuery123.cb_1", true)]
    [InlineData("alert(document.domain)//", false)]
    [InlineData("cb;evil", false)]
    [InlineData("cb\n", false)]
    public async Task Jsonp_OnlyWrapsTheResponseInAPlainFunctionName(string callback, bool wrapped)
    {
        // Both the success and the error writer echo the callback.
        var token = await IssueTokenAsync(_owner);
        foreach (var apiKey in new[] { token, "not-a-token" })
        {
            var response = await _client.GetAsync(
                $"/rest/ping.view?apiKey={Uri.EscapeDataString(apiKey)}&f=jsonp&callback={Uri.EscapeDataString(callback)}");
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(wrapped ? "application/javascript" : "application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.StartsWith(wrapped ? $"{callback}({{" : "{", body);
        }
    }

    [Fact]
    public async Task SystemEndpoints_ReturnExpectedPayloads()
    {
        var token = await IssueTokenAsync(_owner);

        // getLicense
        var licResp = await _client.GetStringAsync($"/rest/getLicense.view?apiKey={Uri.EscapeDataString(token)}&f=json");
        using (var doc = JsonDocument.Parse(licResp))
        {
            var license = doc.RootElement.GetProperty("subsonic-response").GetProperty("license");
            Assert.True(license.GetProperty("valid").GetBoolean());
        }

        // getUser
        var userResp = await _client.GetStringAsync($"/rest/getUser.view?apiKey={Uri.EscapeDataString(token)}&f=json");
        using (var doc = JsonDocument.Parse(userResp))
        {
            var user = doc.RootElement.GetProperty("subsonic-response").GetProperty("user");
            Assert.Equal(_owner.Email, user.GetProperty("username").GetString());
            Assert.True(user.GetProperty("adminRole").GetBoolean());
            Assert.True(user.GetProperty("streamRole").GetBoolean());
        }

        // getOpenSubsonicExtensions
        var extResp = await _client.GetStringAsync($"/rest/getOpenSubsonicExtensions.view?apiKey={Uri.EscapeDataString(token)}&f=json");
        using (var doc = JsonDocument.Parse(extResp))
        {
            var exts = doc.RootElement.GetProperty("subsonic-response").GetProperty("openSubsonicExtensions")
                .EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
            Assert.Contains("formPost", exts);
            Assert.Contains("apiKeyAuthentication", exts);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Library browsing & search with strict member isolation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LibraryBrowsingAndSearch_EnforcesLibraryScopeIsolation()
    {
        var memberToken = await IssueTokenAsync(_member);
        var q = $"apiKey={Uri.EscapeDataString(memberToken)}&f=json";

        // getMusicFolders
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getMusicFolders?{q}")))
        {
            var folders = doc.RootElement.GetProperty("subsonic-response")
                .GetProperty("musicFolders").GetProperty("musicFolder");
            Assert.Equal(1, folders.GetArrayLength());
        }

        // getArtists: Member sees "Member Artist" and "Shared Artist", NEVER "Private Artist".
        string sharedArtistId;
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getArtists.view?{q}")))
        {
            var artists = doc.RootElement.GetProperty("subsonic-response")
                .GetProperty("artists").GetProperty("index")
                .EnumerateArray()
                .SelectMany(idx => idx.GetProperty("artist").EnumerateArray())
                .ToList();
            var names = artists.Select(a => a.GetProperty("name").GetString()).ToList();
            Assert.Contains("Shared Artist", names);
            Assert.Contains("Member Artist", names);
            Assert.DoesNotContain("Private Artist", names);
            sharedArtistId = artists.First(a => a.GetProperty("name").GetString() == "Shared Artist")
                .GetProperty("id").GetString()!;
            Assert.Equal(SubsonicIds.ForArtist("Shared Artist"), sharedArtistId);
        }

        // getArtist
        string sharedAlbumId;
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getArtist.view?id={sharedArtistId}&{q}")))
        {
            var artist = doc.RootElement.GetProperty("subsonic-response").GetProperty("artist");
            Assert.Equal("Shared Artist", artist.GetProperty("name").GetString());
            var album = artist.GetProperty("album")[0];
            Assert.Equal("Shared Album", album.GetProperty("name").GetString());
            sharedAlbumId = album.GetProperty("id").GetString()!;
            Assert.Equal(SubsonicIds.ForAlbum("Shared Artist", "Shared Album"), sharedAlbumId);
        }

        // getAlbumList2
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getAlbumList2.view?type=alphabeticalByName&{q}")))
        {
            var albums = doc.RootElement.GetProperty("subsonic-response")
                .GetProperty("albumList2").GetProperty("album")
                .EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList();
            Assert.Contains("Shared Album", albums);
            Assert.Contains("Member Album", albums);
            Assert.DoesNotContain("Private Album", albums);
        }

        // getAlbum
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getAlbum.view?id={sharedAlbumId}&{q}")))
        {
            var album = doc.RootElement.GetProperty("subsonic-response").GetProperty("album");
            var song = album.GetProperty("song")[0];
            Assert.Equal(SubsonicIds.ForSong(_ownerSharedSong.Id), song.GetProperty("id").GetString());
            Assert.Equal("Shared Symphony", song.GetProperty("title").GetString());
        }

        // getSong: shared succeeds, private returns error 70 (not found)
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getSong.view?id={SubsonicIds.ForSong(_ownerSharedSong.Id)}&{q}")))
        {
            Assert.Equal("Shared Symphony", doc.RootElement.GetProperty("subsonic-response").GetProperty("song").GetProperty("title").GetString());
        }
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getSong.view?id={SubsonicIds.ForSong(_ownerPrivateSong.Id)}&{q}")))
        {
            var sr = doc.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", sr.GetProperty("status").GetString());
            Assert.Equal(70, sr.GetProperty("error").GetProperty("code").GetInt32());
        }

        // getGenres, getSongsByGenre, getRandomSongs, search3
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getGenres.view?{q}")))
        {
            var genres = doc.RootElement.GetProperty("subsonic-response").GetProperty("genres").GetProperty("genre")
                .EnumerateArray().Select(g => g.GetProperty("value").GetString()).ToList();
            Assert.Contains("Electronic", genres);
            Assert.Contains("Indie", genres);
            Assert.DoesNotContain("Jazz", genres);
        }

        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getSongsByGenre.view?genre=Electronic&{q}")))
        {
            var songs = doc.RootElement.GetProperty("subsonic-response").GetProperty("songsByGenre").GetProperty("song");
            Assert.Equal(1, songs.GetArrayLength());
            Assert.Equal("Shared Symphony", songs[0].GetProperty("title").GetString());
        }

        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getRandomSongs.view?size=10&{q}")))
        {
            var songs = doc.RootElement.GetProperty("subsonic-response").GetProperty("randomSongs").GetProperty("song")
                .EnumerateArray().Select(s => s.GetProperty("title").GetString()).ToList();
            Assert.Equal(2, songs.Count);
            Assert.DoesNotContain("Secret Vault Track", songs);
        }

        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/search3.view?query=Secret&{q}")))
        {
            var result = doc.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3");
            Assert.False(result.TryGetProperty("song", out var s) && s.GetArrayLength() > 0);
        }

        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/search3.view?query=Symphony&{q}")))
        {
            var result = doc.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3");
            Assert.Equal(1, result.GetProperty("song").GetArrayLength());
        }
    }

    // -------------------------------------------------------------------------
    // 5. Media: stream (range + transcode), download, getCoverArt (with size)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task MediaEndpoints_SupportRangeStreaming_Transcoding_Download_AndCoverArtScaling()
    {
        var memberToken = await IssueTokenAsync(_member);
        var sharedId = SubsonicIds.ForSong(_ownerSharedSong.Id);
        var privateId = SubsonicIds.ForSong(_ownerPrivateSong.Id);

        // 1. Direct stream with HTTP Range request -> 206 Partial Content
        using (var rangeReq = new HttpRequestMessage(HttpMethod.Get,
                   $"/rest/stream.view?id={sharedId}&apiKey={Uri.EscapeDataString(memberToken)}"))
        {
            rangeReq.Headers.Range = new RangeHeaderValue(0, 9);
            var resp = await _client.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            Assert.Equal("0123456789"u8.ToArray(), bytes);
        }

        // 2. Transcoded stream with maxBitRate & format=mp3
        var transcodeResp = await _client.GetAsync(
            $"/rest/stream.view?id={sharedId}&maxBitRate=128&format=mp3&apiKey={Uri.EscapeDataString(memberToken)}");
        Assert.Equal(HttpStatusCode.OK, transcodeResp.StatusCode);
        var transcodedBytes = await transcodeResp.Content.ReadAsByteArrayAsync();
        Assert.Equal("TRANSCODED-MP3-PAYLOAD"u8.ToArray(), transcodedBytes);
        Assert.Equal(StreamFormat.Mp3, _transcodeCache.LastFormat);
        Assert.Equal(128, _transcodeCache.LastBitrate);

        // 3. Download
        var downloadResp = await _client.GetAsync(
            $"/rest/download.view?id={sharedId}&apiKey={Uri.EscapeDataString(memberToken)}");
        Assert.Equal(HttpStatusCode.OK, downloadResp.StatusCode);
        Assert.Equal("attachment", downloadResp.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(36, (await downloadResp.Content.ReadAsByteArrayAsync()).Length);

        // 4. Cover art with size scaling
        var coverResp = await _client.GetAsync(
            $"/rest/getCoverArt.view?id={sharedId}&size=200&apiKey={Uri.EscapeDataString(memberToken)}");
        Assert.Equal(HttpStatusCode.OK, coverResp.StatusCode);
        Assert.Equal(200, _thumbnailService.LastRequestedSize);

        // 5. Private song stream/cover blocked with Subsonic error 70
        var deniedStream = await _client.GetAsync(
            $"/rest/stream.view?id={privateId}&apiKey={Uri.EscapeDataString(memberToken)}&f=json");
        Assert.Equal(HttpStatusCode.OK, deniedStream.StatusCode);
        using (var doc = JsonDocument.Parse(await deniedStream.Content.ReadAsStringAsync()))
        {
            Assert.Equal(70, doc.RootElement.GetProperty("subsonic-response").GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    // -------------------------------------------------------------------------
    // 6. Interactions: star, unstar, getStarred2, scrobble
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Interactions_StarAndScrobble_RespectOwnRowVsUserSongState()
    {
        var memberToken = await IssueTokenAsync(_member);
        var sharedId = SubsonicIds.ForSong(_ownerSharedSong.Id);
        var q = $"apiKey={Uri.EscapeDataString(memberToken)}&f=json";

        // Member stars Owner's shared song -> writes UserSongState, NOT SongMetadata.LikedAtUtc.
        var starResp = await _client.GetStringAsync($"/rest/star.view?id={sharedId}&{q}");
        using (var doc = JsonDocument.Parse(starResp))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var ownerRow = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == _ownerSharedSong.Id);
            Assert.Null(ownerRow.LikedAtUtc);
            var memberState = await db.UserSongStates.IgnoreQueryFilters()
                .SingleOrDefaultAsync(s => s.UserId == _member.Id && s.SongId == _ownerSharedSong.Id);
            Assert.NotNull(memberState?.LikedAtUtc);
        }

        // getStarred2 shows the starred song for Member.
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getStarred2.view?{q}")))
        {
            var songs = doc.RootElement.GetProperty("subsonic-response").GetProperty("starred2").GetProperty("song");
            Assert.Equal(1, songs.GetArrayLength());
            Assert.Equal(sharedId, songs[0].GetProperty("id").GetString());
        }

        // unstar removes it.
        await _client.GetStringAsync($"/rest/unstar.view?id={sharedId}&{q}");
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync($"/rest/getStarred2.view?{q}")))
        {
            var starred2 = doc.RootElement.GetProperty("subsonic-response").GetProperty("starred2");
            Assert.False(starred2.TryGetProperty("song", out var s) && s.GetArrayLength() > 0);
        }

        // scrobble submission=false (now-playing) does not increment play count.
        var npResp = await _client.GetStringAsync($"/rest/scrobble.view?id={sharedId}&submission=false&{q}");
        using (var doc = JsonDocument.Parse(npResp))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        // scrobble submission=true increments Member's UserSongState.PlayCount (leaving Owner's PlayCount untouched).
        var subResp = await _client.GetStringAsync($"/rest/scrobble.view?id={sharedId}&submission=true&{q}");
        using (var doc = JsonDocument.Parse(subResp))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var ownerRow = await db.Songs.IgnoreQueryFilters().SingleAsync(s => s.Id == _ownerSharedSong.Id);
            Assert.Equal(3, ownerRow.PlayCount);
            var memberState = await db.UserSongStates.IgnoreQueryFilters()
                .SingleAsync(s => s.UserId == _member.Id && s.SongId == _ownerSharedSong.Id);
            Assert.Equal(1, memberState.PlayCount);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Playlists CRUD + ownership enforcement
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Playlists_CrudAndOwnershipEnforcement()
    {
        var ownerToken = await IssueTokenAsync(_owner);
        var memberToken = await IssueTokenAsync(_member);
        var oq = $"apiKey={Uri.EscapeDataString(ownerToken)}&f=json";
        var mq = $"apiKey={Uri.EscapeDataString(memberToken)}&f=json";
        var sharedId = SubsonicIds.ForSong(_ownerSharedSong.Id);
        var memberSongId = SubsonicIds.ForSong(_memberOwnSong.Id);

        // Owner creates a playlist with 1 song.
        string playlistId;
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/createPlaylist.view?name=Roadtrip&songId={sharedId}&{oq}")))
        {
            var pl = doc.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
            playlistId = pl.GetProperty("id").GetString()!;
            Assert.Equal("Roadtrip", pl.GetProperty("name").GetString());
            Assert.Equal(1, pl.GetProperty("songCount").GetInt32());
        }

        // Owner updates playlist name & comment.
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/updatePlaylist.view?playlistId={playlistId}&name=Updated+Roadtrip&comment=Chill&{oq}")))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        // getPlaylist reflects updates.
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/getPlaylist.view?id={playlistId}&{oq}")))
        {
            var pl = doc.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
            Assert.Equal("Updated Roadtrip", pl.GetProperty("name").GetString());
            Assert.Equal("Chill", pl.GetProperty("comment").GetString());
        }

        // Member cannot update or delete Owner's playlist.
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/deletePlaylist.view?id={playlistId}&{mq}")))
        {
            var sr = doc.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", sr.GetProperty("status").GetString());
            Assert.True(sr.GetProperty("error").GetProperty("code").GetInt32() is 50 or 70);
        }

        // Member creates their own playlist, adds a song, removes index 0, and deletes it.
        string memberPlaylistId;
        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/createPlaylist.view?name=MemberMix&songId={memberSongId}&{mq}")))
        {
            memberPlaylistId = doc.RootElement.GetProperty("subsonic-response")
                .GetProperty("playlist").GetProperty("id").GetString()!;
        }

        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/updatePlaylist.view?playlistId={memberPlaylistId}&songIdToAdd={sharedId}&songIndexToRemove=0&{mq}")))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/getPlaylist.view?id={memberPlaylistId}&{mq}")))
        {
            var entries = doc.RootElement.GetProperty("subsonic-response").GetProperty("playlist").GetProperty("entry");
            Assert.Equal(1, entries.GetArrayLength());
            Assert.Equal(sharedId, entries[0].GetProperty("id").GetString());
        }

        using (var doc = JsonDocument.Parse(await _client.GetStringAsync(
                   $"/rest/deletePlaylist.view?id={memberPlaylistId}&{mq}")))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }
    }

    [Theory]
    [InlineData(PlaylistCollaboratorRole.Viewer)]
    [InlineData(PlaylistCollaboratorRole.Editor)]
    public async Task Playlists_CollaboratorsHaveTheSameRightsAsInTheWebApp(PlaylistCollaboratorRole role)
    {
        var mq = $"apiKey={Uri.EscapeDataString(await IssueTokenAsync(_member))}&f=json";
        var sharedId = SubsonicIds.ForSong(_ownerSharedSong.Id);
        var memberSongId = SubsonicIds.ForSong(_memberOwnSong.Id);
        int id;
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var playlist = new Playlist { OwnerUserId = _owner.Id, Name = "Mine", Description = "Private", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow };
            playlist.Entries.Add(new PlaylistEntry { SongId = _ownerSharedSong.Id, Position = 0, AddedByUserId = _owner.Id, AddedAtUtc = DateTime.UtcNow });
            playlist.Collaborators.Add(new PlaylistCollaborator { UserId = _member.Id, Role = role, InvitedByUserId = _owner.Id, AddedAtUtc = DateTime.UtcNow });
            db.Playlists.Add(playlist);
            await db.SaveChangesAsync();
            id = playlist.Id;
        }
        var pl = SubsonicIds.ForPlaylist(id);

        Assert.Equal("ok", await StatusAsync($"/rest/getPlaylist.view?id={pl}&{mq}"));
        foreach (var refused in new[]
        {
            $"/rest/deletePlaylist.view?id={pl}",
            $"/rest/updatePlaylist.view?playlistId={pl}&name=Taken",
            $"/rest/updatePlaylist.view?playlistId={pl}&comment=Taken",
            $"/rest/updatePlaylist.view?playlistId={pl}&name=Taken&songIndexToRemove=0",
            $"/rest/createPlaylist.view?playlistId={pl}&name=Taken&songId={memberSongId}",
        })
            Assert.Equal("failed", await StatusAsync($"{refused}&{mq}"));

        var editor = role == PlaylistCollaboratorRole.Editor;
        var expected = editor ? "ok" : "failed";
        Assert.Equal(expected, await StatusAsync($"/rest/updatePlaylist.view?playlistId={pl}&songIdToAdd={memberSongId}&{mq}"));
        Assert.Equal(expected, await StatusAsync($"/rest/createPlaylist.view?playlistId={pl}&songId={memberSongId}&songId={sharedId}&{mq}"));
        Assert.Equal(editor ? [(_memberOwnSong.Id, _member.Id), (_ownerSharedSong.Id, _owner.Id)] : [(_ownerSharedSong.Id, _owner.Id)], await EntriesAsync());
        Assert.Equal(expected, await StatusAsync($"/rest/updatePlaylist.view?playlistId={pl}&songIndexToRemove=0&{mq}"));
        Assert.Equal([(_ownerSharedSong.Id, _owner.Id)], await EntriesAsync());

        async Task<string?> StatusAsync(string url)
        {
            using var doc = JsonDocument.Parse(await _client.GetStringAsync(url));
            return doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString();
        }

        async Task<List<(int, Guid)>> EntriesAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
            var playlist = await db.Playlists.IgnoreQueryFilters().AsNoTracking().Include(p => p.Entries).SingleAsync(p => p.Id == id);
            Assert.Equal(("Mine", "Private"), (playlist.Name, playlist.Description));
            return playlist.Entries.OrderBy(e => e.Position).Select(e => (e.SongId, e.AddedByUserId!.Value)).ToList();
        }
    }

    // -------------------------------------------------------------------------
    // 8. Guardrails: Demo read-only and Member capability checks (GET & POST)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("star")]
    [InlineData("unstar")]
    [InlineData("scrobble")]
    [InlineData("createPlaylist")]
    [InlineData("updatePlaylist")]
    [InlineData("deletePlaylist")]
    public async Task DemoUser_BlockedWithError50_OnAllWriteMethods_OverGetAndPost(string method)
    {
        var demoToken = await IssueTokenAsync(_demo);
        var sharedId = SubsonicIds.ForSong(_ownerSharedSong.Id);

        // Read still works for Demo.
        var pingResp = await _client.GetStringAsync($"/rest/ping.view?apiKey={Uri.EscapeDataString(demoToken)}&f=json");
        using (var doc = JsonDocument.Parse(pingResp))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }

        // Write over HTTP GET -> HTTP 200, Subsonic error code 50.
        var getResp = await _client.GetAsync(
            $"/rest/{method}.view?id={sharedId}&name=Demo&playlistId=pl-1&apiKey={Uri.EscapeDataString(demoToken)}&f=json");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        using (var doc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync()))
        {
            var sr = doc.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", sr.GetProperty("status").GetString());
            Assert.Equal(50, sr.GetProperty("error").GetProperty("code").GetInt32());
        }

        // Write over HTTP POST -> HTTP 200, Subsonic error code 50.
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = sharedId,
            ["name"] = "Demo",
            ["playlistId"] = "pl-1",
            ["apiKey"] = demoToken,
            ["f"] = "json",
        });
        var postResp = await _client.PostAsync($"/rest/{method}.view", form);
        Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
        using (var doc = JsonDocument.Parse(await postResp.Content.ReadAsStringAsync()))
        {
            var sr = doc.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", sr.GetProperty("status").GetString());
            Assert.Equal(50, sr.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Theory]
    [InlineData("star")]
    [InlineData("unstar")]
    [InlineData("scrobble")]
    public async Task MemberWithoutTrackListeningCapability_BlockedWithError50_OverGetAndPost(string method)
    {
        var token = await IssueTokenAsync(_memberNoListen);
        var sharedId = SubsonicIds.ForSong(_ownerSharedSong.Id);

        var getResp = await _client.GetAsync(
            $"/rest/{method}.view?id={sharedId}&apiKey={Uri.EscapeDataString(token)}&f=json");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        using (var doc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync()))
        {
            var sr = doc.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", sr.GetProperty("status").GetString());
            Assert.Equal(50, sr.GetProperty("error").GetProperty("code").GetInt32());
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = sharedId,
            ["apiKey"] = token,
            ["f"] = "json",
        });
        var postResp = await _client.PostAsync($"/rest/{method}.view", form);
        Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
        using (var doc = JsonDocument.Parse(await postResp.Content.ReadAsStringAsync()))
        {
            var sr = doc.RootElement.GetProperty("subsonic-response");
            Assert.Equal("failed", sr.GetProperty("status").GetString());
            Assert.Equal(50, sr.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    // -------------------------------------------------------------------------
    // Test doubles
    // -------------------------------------------------------------------------

    private sealed class MutableTestAuthHeader
    {
        public Dictionary<Guid, CurrentUser> Users { get; } = [];

        public void Register(User user) =>
            Users[user.Id] = new CurrentUser(user.Id, user.Email, user.Role, user.DisplayName, user.Capabilities);
    }

    private sealed class TestSecretProtector : ISecretColumnProtector
    {
        public List<string> ProtectedPlaintexts { get; } = [];

        public string Protect(string plaintext)
        {
            ProtectedPlaintexts.Add(plaintext);
            return SecretColumnProtector.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext));
        }

        public string? Unprotect(string stored)
        {
            if (!stored.StartsWith(SecretColumnProtector.Prefix, StringComparison.Ordinal))
                return stored;
            return Encoding.UTF8.GetString(Convert.FromBase64String(stored[SecretColumnProtector.Prefix.Length..]));
        }
    }

    private sealed class FixedOwnerLookup(Guid ownerId) : IOwnerLookupService
    {
        public Guid OwnerUserId => ownerId;
    }

    private sealed class FakeTranscodeCache : ITranscodeCacheService
    {
        public string? OutputPath { get; set; }
        public StreamFormat? LastFormat { get; private set; }
        public int? LastBitrate { get; private set; }

        public Task<TranscodeResult> GetOrTranscodeAsync(
            string sourcePath,
            StreamFormat format,
            int bitrate,
            DecodePool pool = DecodePool.Library,
            CancellationToken ct = default)
        {
            LastFormat = format;
            LastBitrate = bitrate;
            return Task.FromResult(new TranscodeResult(
                TranscodeOutcome.Ok,
                FilePath: OutputPath,
                ContentType: "audio/mpeg",
                ETag: "\"fake-etag\"",
                FromCache: true));
        }
    }

    private sealed class FakeCoverArtResolver : ICoverArtResolver
    {
        public string? FilePath { get; set; }

        public ResolvedCover? Resolve(string audioFilePath) =>
            FilePath is null ? null : new ResolvedCover { FilePath = FilePath, ContentType = "image/png" };

        public bool DirectoryHasCoverImage(string? directory) => FilePath is not null;
    }

    private sealed class FakeCoverThumbnailService : ICoverThumbnailService
    {
        public string CacheDirectory => Path.GetTempPath();
        public int? LastRequestedSize { get; private set; }

        public Task<string?> GetCachedPathAsync(string identityPath, long identityStamp, int requestedSize, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<ResolvedCover?> TryGetCachedThumbnailAsync(string identityPath, int size, CancellationToken ct = default) =>
            Task.FromResult<ResolvedCover?>(null);

        public Task<ResolvedCover?> GetThumbnailAsync(ResolvedCover source, string identityPath, int size, CancellationToken ct = default)
        {
            LastRequestedSize = size;
            return Task.FromResult<ResolvedCover?>(new ResolvedCover
            {
                Bytes = [0x52, 0x49, 0x46, 0x46],
                ContentType = "image/webp",
            });
        }

        public void Prewarm(ResolvedCover source, string identityPath) { }
    }

    private sealed class NoopPcmDecoder : IPcmDecoder
    {
        public Task<long?> CountFramesAsync(string path, DecodePool pool, CancellationToken ct) => Task.FromResult<long?>(null);
        public Task<Stream?> OpenAsync(DecodeRequest request, CancellationToken ct) => Task.FromResult<Stream?>(null);
    }

    private sealed class NoopPlaylistCoverStore : IPlaylistCoverStore
    {
        public Task<string> SaveAsync(int playlistId, byte[] bytes, string contentType, CancellationToken ct) => Task.FromResult(string.Empty);
        public Task DeleteAsync(string? path, CancellationToken ct) => Task.CompletedTask;
        public bool Exists(string? path) => false;
    }

    private sealed class NoopPlaylistExporter : ILibraryPlaylistExporter
    {
        public Task<LibraryPlaylistExportResult> RunAsync(CancellationToken ct = default) =>
            Task.FromResult(new LibraryPlaylistExportResult(0, 0, 0));
        public Task RemoveFileAsync(string? filePath, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopNavidromeLikeEnqueuer : INavidromeLikeEnqueuer
    {
        public void TryEnqueue(int songId, Guid ownerUserId) { }
    }

    private sealed class NoopTrackSyncEnqueuer : ITrackSyncEnqueuer
    {
        public void TryEnqueue(int songId, Guid ownerUserId) { }
    }

    private sealed class NoopSpotifyLikeMirrorTrigger : ISpotifyLikeMirrorTrigger
    {
        public void Wake(Guid ownerUserId) { }
    }
}
