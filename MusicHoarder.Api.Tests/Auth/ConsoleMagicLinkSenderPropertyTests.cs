using CsCheck;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Tests.Download;

namespace MusicHoarder.Api.Tests.Auth;

public class ConsoleMagicLinkSenderPropertyTests
{
    private static readonly Gen<string> Forged = Gen.String[Gen.OneOf(
        Gen.Char['a', 'z'], Gen.Const('\r'), Gen.Const('\n'), Gen.Const(' '), Gen.Const('['), Gen.Const(']')), 1, 30];

    private static readonly Gen<string> Email =
        Gen.Select(Gen.String[Gen.Char['a', 'z'], 3, 10], Forged, (local, injected) => $"{local}{injected}@example.com");

    private static readonly Gen<string> Url =
        Forged.Select(injected => $"https://app.example/auth/callback?token=abc{injected}");

    [Fact]
    [Trait("Regression", "#122")]
    public void A_logged_magic_link_is_one_line_and_never_carries_the_email()
    {
        Gen.Select(Email, Url, Gen.OneOf(UserRole.Admin, UserRole.Demo, UserRole.Member))
            .Sample((email, url, role) =>
            {
                var logger = new RecordingLogger<ConsoleMagicLinkSender>();
                var sender = new ConsoleMagicLinkSender(logger);

                sender.SendAsync(new User { Id = Guid.NewGuid(), Email = email, Role = role }, url).GetAwaiter().GetResult();
                sender.SendInviteAsync(new User { Id = Guid.NewGuid(), Email = email, Role = role }, email, url)
                    .GetAwaiter().GetResult();

                Assert.Equal(2, logger.Messages.Count);
                Assert.All(logger.Messages, m =>
                {
                    Assert.DoesNotContain('\r', m.Message);
                    Assert.DoesNotContain('\n', m.Message);
                    Assert.DoesNotContain(email, m.Message);
                });
            });
    }
}
