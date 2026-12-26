using System.Net;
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
        var keyOnly = Resolve(resendApiKey: "re_test_key");
        var keyedWithSender = Resolve(resendApiKey: "re_test_key", fromAddress: "auth@example.com");

        Assert.IsType<ResendMagicLinkSender>(blank);
        Assert.IsType<ResendMagicLinkSender>(keyOnly);
        Assert.IsType<ResendMagicLinkSender>(keyedWithSender);
        Assert.True(blank.IsConsoleFallback);
        Assert.True(keyOnly.IsConsoleFallback);
        Assert.False(keyedWithSender.IsConsoleFallback);
    }

    [Fact]
    public async Task Key_with_placeholder_sender_stays_in_console_fallback()
    {
        var (sender, _, logs) = Create(apiKey: "re_test_key", fromAddress: ResendOptions.PlaceholderAddress);

        var delivery = await sender.SendAsync(Member, "https://example.test/auth?t=placeholder");

        Assert.True(sender.IsConsoleFallback);
        Assert.Equal(LinkDelivery.Console, delivery);
        Assert.Contains(logs.Lines, l => l.Contains("[MAGIC LINK]") && l.Contains("https://example.test/auth?t=placeholder"));
    }

    [Fact]
    public async Task Blank_key_sends_an_invite_through_the_console_logger()
    {
        var (sender, _, logs) = Create(apiKey: "  ");

        var delivery = await sender.SendInviteAsync(Member, "friend@example.test", "https://example.test/invite/xyz");

        Assert.Equal(LinkDelivery.Console, delivery);
        Assert.Contains(logs.Lines, l => l.Contains("[FRIEND INVITE]") && l.Contains("https://example.test/invite/xyz"));
    }

    [Fact]
    public void IsConsoleFallback_follows_key_and_valid_sender_when_changed_after_construction()
    {
        var (sender, options, _) = Create(apiKey: "");
        Assert.True(sender.IsConsoleFallback);

        // Key alone with placeholder sender does not activate Resend.
        options.CurrentValue = new ResendOptions { ApiKey = "re_saved_later" };
        Assert.True(sender.IsConsoleFallback);

        // Adding a verified sender activates Resend.
        options.CurrentValue = new ResendOptions { ApiKey = "re_saved_later", FromAddress = "MusicHoarder <auth@example.com>" };
        Assert.False(sender.IsConsoleFallback);

        options.CurrentValue = new ResendOptions { ApiKey = "", FromAddress = "MusicHoarder <auth@example.com>" };
        Assert.True(sender.IsConsoleFallback);
    }

    [Fact]
    public async Task Demo_user_never_reaches_resend_even_with_a_key_and_sender()
    {
        var (sender, _, logs) = Create(apiKey: "re_test_key", fromAddress: "auth@example.com");
        var demo = new User { Id = Guid.NewGuid(), Role = UserRole.Demo, Email = "demo@example.test" };

        var delivery = await sender.SendAsync(demo, "https://example.test/auth?t=demo");

        Assert.Equal(LinkDelivery.Console, delivery);
        Assert.Contains(logs.Lines, l => l.Contains("[MAGIC LINK]"));
    }

    [Fact]
    public async Task The_email_names_the_configured_lifetime()
    {
        var resend = new AnsweringHandler(HttpStatusCode.OK);
        var (sender, _, _) = Create("re_test_key", "MusicHoarder <auth@example.com>", resend);

        await sender.SendAsync(Member, "https://example.test/auth?t=member");

        Assert.Contains("expires in 5 minutes", resend.Sent);
    }

    [Fact]
    public async Task A_deleted_account_is_told_at_its_old_address()
    {
        var resend = new AnsweringHandler(HttpStatusCode.OK);
        var (sender, _, _) = Create("re_test_key", "MusicHoarder <auth@example.com>", resend);

        var delivery = await sender.SendAccountDeletedAsync(Member.Id, "gone@example.test");

        Assert.Equal(LinkDelivery.Email, delivery);
        Assert.Contains("\"to\":[\"gone@example.test\"]", resend.Sent);
        Assert.Contains("has been deleted", resend.Sent);
    }

    [Theory]
    [InlineData("re_test_key")]
    [InlineData("")]
    public async Task The_address_of_a_deleted_account_is_in_no_log_or_error(string apiKey)
    {
        var (sender, _, logs) = Create(
            apiKey, "MusicHoarder <auth@example.com>", new AnsweringHandler(HttpStatusCode.UnprocessableEntity));

        var error = await Record.ExceptionAsync(() => sender.SendAccountDeletedAsync(Member.Id, "gone@example.test"));

        Assert.Equal(apiKey != "", error is not null);
        Assert.DoesNotContain("gone@", error + string.Join('\n', logs.Lines));
    }

    private static (ResendMagicLinkSender Sender, MutableOptionsMonitor<ResendOptions> Options, ListLoggerProvider Logs)
        Create(string apiKey, string? fromAddress = null, HttpMessageHandler? handler = null)
    {
        var logs = new ListLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
        var opts = new ResendOptions { ApiKey = apiKey };
        if (fromAddress is not null)
            opts.FromAddress = fromAddress;
        var options = new MutableOptionsMonitor<ResendOptions>(opts);
        var sender = new ResendMagicLinkSender(
            new HttpClient(handler ?? new FailingHandler()),
            options,
            new MutableOptionsMonitor<AuthOptions>(new AuthOptions { MagicLinkTtlMinutes = 5 }),
            new ConsoleMagicLinkSender(factory.CreateLogger<ConsoleMagicLinkSender>()),
            factory.CreateLogger<ResendMagicLinkSender>());
        return (sender, options, logs);
    }

    private static IMagicLinkSender Resolve(string? resendApiKey, string? fromAddress = null)
    {
        var data = new Dictionary<string, string?> { ["Resend:ApiKey"] = resendApiKey };
        if (fromAddress is not null)
            data["Resend:FromAddress"] = fromAddress;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(data)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddMusicHoarderServices();

        return services.BuildServiceProvider().GetRequiredService<IMagicLinkSender>();
    }

    /// <summary>Answers as Resend can: with the address in the body.</summary>
    private sealed class AnsweringHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public string Sent { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(Sent) };
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The test must not reach Resend.");
    }
}
