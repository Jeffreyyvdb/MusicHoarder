using System.Reflection;
using MusicHoarder.Api.Composition;

namespace MusicHoarder.Api.Tests.Composition;

public sealed class SingletonHttpClientFactoryTests
{
    [Fact]
    public void Create_preserves_custom_timeout_base_address_redirect_connect_timeout_and_user_agent()
    {
        var baseAddress = new Uri("https://musicbrainz.org/ws/2/");
        var userAgent = "MusicHoarder/1.0 (+https://github.com/Jeffreyyvdb/MusicHoarder)";

        using var client = SingletonHttpClientFactory.Create(
            timeout: TimeSpan.FromSeconds(30),
            baseAddress: baseAddress,
            allowAutoRedirect: false,
            connectTimeout: TimeSpan.FromSeconds(10),
            userAgent: userAgent);
        var handler = ExtractPrimaryHandler(client);

        Assert.Equal(TimeSpan.FromMinutes(5), handler.PooledConnectionLifetime);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(TimeSpan.FromSeconds(10), handler.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal(baseAddress, client.BaseAddress);
        Assert.Equal(userAgent, client.DefaultRequestHeaders.UserAgent.ToString());
    }

    private static SocketsHttpHandler ExtractPrimaryHandler(HttpClient client)
    {
        var field = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<SocketsHttpHandler>(field.GetValue(client));
    }
}
