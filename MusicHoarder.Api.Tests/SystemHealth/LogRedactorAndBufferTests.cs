using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Observability;

namespace MusicHoarder.Api.Tests.SystemHealth;

public class LogRedactorAndBufferTests
{
    [Fact]
    public void Redactor_scrubs_configured_secrets_and_known_credential_patterns()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Resend:ApiKey"] = "re_live_resend_secret_987654",
                ["Spotify:ClientSecret"] = "spotify_client_secret_abcdef123",
                ["MusicEnricher:AcoustIdApiKey"] = "acoustid_key_xyz98765",
                ["Slskd:ApiKey"] = "slskd_secret_token_55555",
                ["QualityGrading:ApiKey"] = "sk-or-v1-openrouter-secret-1234567890",
            })
            .Build();

        var redactor = new LogRedactor(config);

        var input = string.Join('\n',
            "Resend failed with key re_live_resend_secret_987654",
            "Spotify secret=spotify_client_secret_abcdef123",
            "AcoustID acoustid_key_xyz98765",
            "slskd X-API-Key: slskd_secret_token_55555",
            "Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.payload.sig",
            "Cookie: SAPISID=yt_secret_cookie_1; __Secure-3PSID=yt_secret_cookie_2",
            "Invite https://music.example/api/invite/inv_secret_token_999",
            "Share https://music.example/share/shr_secret_token_888",
            "Magic https://music.example/auth/verify?token=magic_secret_token_777",
            "OpenRouter sk-or-v1-openrouter-secret-1234567890",
            "Basic url http://admin:supersecret@slskd:5030/api/v0/application");

        var redacted = redactor.Redact(input);

        Assert.DoesNotContain("re_live_resend_secret_987654", redacted);
        Assert.DoesNotContain("spotify_client_secret_abcdef123", redacted);
        Assert.DoesNotContain("acoustid_key_xyz98765", redacted);
        Assert.DoesNotContain("slskd_secret_token_55555", redacted);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9", redacted);
        Assert.DoesNotContain("yt_secret_cookie_1", redacted);
        Assert.DoesNotContain("yt_secret_cookie_2", redacted);
        Assert.DoesNotContain("inv_secret_token_999", redacted);
        Assert.DoesNotContain("shr_secret_token_888", redacted);
        Assert.DoesNotContain("magic_secret_token_777", redacted);
        Assert.DoesNotContain("openrouter-secret-1234567890", redacted);
        Assert.DoesNotContain("admin:supersecret", redacted);
        Assert.Contains(LogRedactor.RedactedPlaceholder, redacted);
    }

    [Theory]
    [InlineData("Login link sent to someone.else+tag@mail.example.org", "someone.else+tag@mail.example.org")]
    [InlineData("Host=db;Username=app;Password=hunter2hunter2;Database=music", "hunter2hunter2")]
    [InlineData("Host=db;Pwd='two words; here';Database=music", "two words; here")]
    [InlineData("{\"password\": \"json-hunter2\"}", "json-hunter2")]
    public void Redactor_scrubs_emails_and_connection_string_passwords(string line, string secret)
    {
        var redacted = new LogRedactor().Redact(line);

        Assert.DoesNotContain(secret, redacted);
        Assert.Contains(LogRedactor.RedactedPlaceholder, redacted);
    }

    [Fact]
    public void Redactor_picks_up_a_secret_that_changes_at_runtime()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Slskd:ApiKey"] = "first-value-123" })
            .Build();
        var redactor = new LogRedactor(config);
        Assert.DoesNotContain("first-value-123", redactor.Redact("key first-value-123"));

        config["Slskd:ApiKey"] = "second-value-456";
        config.Reload();

        Assert.DoesNotContain("second-value-456", redactor.Redact("key second-value-456"));
    }

    [Fact]
    public void Buffer_provider_excludes_ConsoleMagicLinkSender_and_HostingDiagnostics()
    {
        var buffer = new InMemoryLogBuffer(new LogRedactor());
        using var provider = new InMemoryLogBufferProvider(buffer);

        var magicLogger = provider.CreateLogger(typeof(ConsoleMagicLinkSender).FullName!);
        var hostingLogger = provider.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
        var normalLogger = provider.CreateLogger("MusicHoarder.Api.Download.WishlistDownloader");

        magicLogger.LogInformation("[MAGIC LINK] for user 123: https://app.example/auth/consume?token=live-magic-token");
        hostingLogger.LogInformation("Request starting GET https://app.example/api/invite/live-invite-token");
        normalLogger.LogWarning("DownloadDirectory is empty; skipping queued item");

        var result = buffer.Query();
        Assert.Single(result.Entries);
        Assert.Contains("DownloadDirectory is empty", result.Entries[0].Message);
        Assert.DoesNotContain("live-magic-token", InMemoryLogBuffer.FormatPlainText(result.Entries));
        Assert.DoesNotContain("live-invite-token", InMemoryLogBuffer.FormatPlainText(result.Entries));
    }

    [Fact]
    public void Buffer_enforces_entry_and_byte_ceilings()
    {
        var entryCapped = new InMemoryLogBuffer(new LogRedactor(), maxEntries: 5, maxBytes: 1024 * 1024);
        for (var i = 1; i <= 12; i++)
            entryCapped.Add(LogLevel.Information, "Test.Cat", $"msg-{i}");

        Assert.Equal(5, entryCapped.Count);
        var entries = entryCapped.Query().Entries;
        Assert.Equal("msg-8", entries[0].Message);
        Assert.Equal("msg-12", entries[^1].Message);

        var byteCapped = new InMemoryLogBuffer(new LogRedactor(), maxEntries: 100, maxBytes: 1_000);
        for (var i = 1; i <= 20; i++)
            byteCapped.Add(LogLevel.Warning, "Test.Cat", new string('a', 150) + $"-{i}");

        Assert.True(byteCapped.CurrentBytes <= 1_000);
        Assert.True(byteCapped.Count < 20);
        Assert.True(byteCapped.Count >= 1);
    }

    [Fact]
    public void Buffer_filters_by_minLevel_and_search_query()
    {
        var buffer = new InMemoryLogBuffer(new LogRedactor());
        buffer.Add(LogLevel.Information, "YtDlpProvider", "Retry succeeded");
        buffer.Add(LogLevel.Warning, "WishlistDownloader", "DownloadDirectory is empty");
        buffer.Add(LogLevel.Error, "AcoustIdClient", "Fingerprint lookup timeout");

        var warnAndUp = buffer.Query(minLevel: LogLevel.Warning);
        Assert.Equal(2, warnAndUp.Entries.Count);
        Assert.Equal(3, warnAndUp.TotalBuffered);
        Assert.Equal(2, warnAndUp.TotalMatched);

        var search = buffer.Query(minLevel: LogLevel.Trace, search: "acoustid");
        Assert.Single(search.Entries);
        Assert.Equal("AcoustIdClient", search.Entries[0].Category);
    }
}
