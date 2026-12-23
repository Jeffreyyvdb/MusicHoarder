using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Auth.Middleware;
using MusicHoarder.Api.Options;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Invariants;
using MusicHoarder.Api.Tests.Persistence;

namespace MusicHoarder.Api.Tests.Auth;

/// <summary>A sign-in link request keeps working with a User-Agent longer than the 512 characters its column holds.</summary>
public class SignInLinkUserAgentLengthTests
{
    private const string Known = "member@example.test";
    private const string Unknown = "nobody@example.test";

    private static readonly string Ordinary = new('a', 20);
    private static readonly string TooLong = new('a', 600);
    // Kestrel decodes headers as UTF-8, so a character outside the BMP can straddle the column's
    // length. Half of its surrogate pair cannot be encoded for Postgres.
    private static readonly string TooLongSplittingAPair = new string('a', 511) + "\U0001F3B5" + new string('a', 87);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestLink_long_user_agent_fits_its_column(bool splitsAPair)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await SeedAsync(() => new MusicHoarderDbContext(options));

        var userAgent = splitsAPair ? TooLongSplittingAPair : TooLong;
        Assert.Equal(200, await PostAsync(() => new MusicHoarderDbContext(options), Known, userAgent));
        Assert.Equal(200, await PostAsync(() => new MusicHoarderDbContext(options), Unknown, userAgent));

        await using var db = new MusicHoarderDbContext(options);
        var column = db.Model.FindEntityType(typeof(MagicLinkToken))!
            .FindProperty(nameof(MagicLinkToken.RequestedUserAgent))!.GetMaxLength()!.Value;
        var stored = (await db.MagicLinkTokens.SingleAsync()).RequestedUserAgent!;
        Assert.True(stored.Length <= column, $"{stored.Length} characters written to a {column}-character column");
        new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(stored);
    }

    [PostgresFact]
    public async Task Request_link_answers_200_for_any_user_agent_on_postgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(() => database.NewContext());

        var answers = new List<string>();
        foreach (var (name, userAgent) in new[] { ("ordinary", Ordinary), ("long", TooLong), ("split pair", TooLongSplittingAPair) })
            answers.Add($"{name}: known={await PostAsync(() => database.NewContext(), Known, userAgent)} "
                + $"unknown={await PostAsync(() => database.NewContext(), Unknown, userAgent)}");
        Assert.Equal(
            ["ordinary: known=200 unknown=200", "long: known=200 unknown=200", "split pair: known=200 unknown=200"],
            answers);
    }

    private static async Task SeedAsync(Func<MusicHoarderDbContext> ctx)
    {
        await using var db = ctx();
        db.Users.Add(new User
        {
            Id = Guid.NewGuid(),
            Email = Known,
            EmailNormalized = User.Normalize(Known),
            Role = UserRole.Member,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<int> PostAsync(Func<MusicHoarderDbContext> ctx, string email, string userAgent)
    {
        var sender = new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => ctx());
        services.AddSingleton<IMagicLinkSender>(sender);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new FrontendOptions { PublicBaseUrl = "http://music.example" }));
        services.AddSingleton<IAuthService>(sp => new AuthService(
            sp.GetRequiredService<IServiceScopeFactory>(), sender, new TestHostEnvironment("Production"),
            new TestOptionsMonitor<AuthOptions>(new AuthOptions()), NullLogger<AuthService>.Instance));
        // The route table binds a handler's body record from the services.
        services.AddSingleton(new MusicHoarder.Api.Endpoints.RequestLinkBody(email));

        await using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = provider };
        http.Request.Method = "POST";
        http.Request.Path = "/api/auth/request-link";
        http.Request.Headers.UserAgent = userAgent;
        http.Response.Body = new MemoryStream();
        var route = RouteTable.Resolve("POST", "/api/auth/request-link")!;
        http.SetEndpoint(route.Endpoint);
        var middleware = new RequireAuthMiddleware(route.Endpoint.RequestDelegate!);
        await middleware.InvokeAsync(http, new TestCurrentUserAccessor());
        return http.Response.StatusCode;
    }

    private sealed class TestHostEnvironment(string env) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = env;
        public string ApplicationName { get; set; } = "MusicHoarder.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class TestOptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
