using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Composition;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>
/// The startup banner, the /api/auth/request-link <c>magicLinkInLogs</c> flag and the invite
/// endpoints key off <see cref="IMagicLinkSender.IsConsoleFallback"/>. It follows the Resend key as
/// it is now: a blank key sends through the console logger, a key saved later takes effect at once.
/// </summary>
public class MagicLinkSenderSelectionTests
{
    private static readonly User Member = new() { Id = Guid.NewGuid(), Role = UserRole.Member, Email = "m@example.test" };

    [Fact]
    public void Container_resolves_the_same_sender_whatever_the_key_is()
    {
        var blank = Resolve(resendApiKey: null);
        var keyed = Resolve(resendApiKey: "re_test_key");

        Assert.IsType<ResendMagicLinkSender>(blank);
        Assert.IsType<ResendMagicLinkSender>(keyed);
        Assert.True(blank.IsConsoleFallback);
        Assert.False(keyed.IsConsoleFallback);
    }

    [Fact]
    public async Task Blank_key_sends_the_link_through_the_console_logger()
    {
        var (sender, _, logs) = Create(apiKey: "");

        await sender.SendAsync(Member, "https://example.test/auth?t=abc");

        Assert.True(sender.IsConsoleFallback);
        Assert.Contains(logs.Lines, l => l.Contains("[MAGIC LINK]") && l.Contains("https://example.test/auth?t=abc"));
    }

    [Fact]
    public async Task Blank_key_sends_an_invite_through_the_console_logger()
    {
        var (sender, _, logs) = Create(apiKey: "  ");

        await sender.SendInviteAsync(Member, "friend@example.test", "https://example.test/invite/xyz");

        Assert.Contains(logs.Lines, l => l.Contains("[FRIEND INVITE]") && l.Contains("https://example.test/invite/xyz"));
    }

    [Fact]
    public void IsConsoleFallback_follows_the_key_when_it_changes_after_construction()
    {
        var (sender, options, _) = Create(apiKey: "");
        Assert.True(sender.IsConsoleFallback);

        options.CurrentValue = new ResendOptions { ApiKey = "re_saved_later" };
        Assert.False(sender.IsConsoleFallback);

        options.CurrentValue = new ResendOptions { ApiKey = "" };
        Assert.True(sender.IsConsoleFallback);
    }

    [Fact]
    public async Task Demo_user_never_reaches_resend_even_with_a_key()
    {
        var (sender, _, logs) = Create(apiKey: "re_test_key");
        var demo = new User { Id = Guid.NewGuid(), Role = UserRole.Demo, Email = "demo@example.test" };

        await sender.SendAsync(demo, "https://example.test/auth?t=demo");

        Assert.Contains(logs.Lines, l => l.Contains("[MAGIC LINK]"));
    }

    private static (ResendMagicLinkSender Sender, MutableOptionsMonitor<ResendOptions> Options, ListLoggerProvider Logs)
        Create(string apiKey)
    {
        var logs = new ListLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var options = new MutableOptionsMonitor<ResendOptions>(new ResendOptions { ApiKey = apiKey });
        var sender = new ResendMagicLinkSender(
            new HttpClient(new FailingHandler()),
            options,
            new ConsoleMagicLinkSender(factory.CreateLogger<ConsoleMagicLinkSender>()),
            factory.CreateLogger<ResendMagicLinkSender>());
        return (sender, options, logs);
    }

    private static IMagicLinkSender Resolve(string? resendApiKey)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Resend:ApiKey"] = resendApiKey })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddMusicHoarderServices();

        return services.BuildServiceProvider().GetRequiredService<IMagicLinkSender>();
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The test must not reach Resend.");
    }
}
