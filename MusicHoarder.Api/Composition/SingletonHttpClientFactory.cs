namespace MusicHoarder.Api.Composition;

/// <summary>
/// Builds long-lived <see cref="HttpClient"/> instances for singleton services backed by a
/// <see cref="SocketsHttpHandler"/> with a bounded <see cref="SocketsHttpHandler.PooledConnectionLifetime"/>,
/// so idle pooled connections rotate periodically and pick up DNS or container IP changes without
/// layering <c>AddStandardResilienceHandler()</c>'s timeouts or automatic 429 retries onto clients
/// that manage their own pacing or long-running deadlines.
/// </summary>
internal static class SingletonHttpClientFactory
{
    internal static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(5);

    internal static SocketsHttpHandler CreateHandler(
        bool? allowAutoRedirect = null,
        TimeSpan? connectTimeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = DefaultPooledConnectionLifetime,
        };

        if (allowAutoRedirect.HasValue)
            handler.AllowAutoRedirect = allowAutoRedirect.Value;

        if (connectTimeout.HasValue)
            handler.ConnectTimeout = connectTimeout.Value;

        return handler;
    }

    internal static HttpClient Create(
        TimeSpan? timeout = null,
        Uri? baseAddress = null,
        bool? allowAutoRedirect = null,
        TimeSpan? connectTimeout = null,
        string? userAgent = null)
    {
        var handler = CreateHandler(
            allowAutoRedirect: allowAutoRedirect,
            connectTimeout: connectTimeout);

        var client = new HttpClient(handler);

        if (timeout.HasValue)
            client.Timeout = timeout.Value;

        if (baseAddress is not null)
            client.BaseAddress = baseAddress;

        if (!string.IsNullOrWhiteSpace(userAgent))
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);

        return client;
    }
}
