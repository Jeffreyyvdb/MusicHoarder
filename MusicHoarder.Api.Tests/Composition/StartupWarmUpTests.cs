using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Invariants;

namespace MusicHoarder.Api.Tests.Composition;

public class StartupWarmUpTests
{
    [Fact]
    public void Every_read_is_a_route_the_api_has()
    {
        foreach (var (route, _) in StartupWarmUp.Reads)
            Assert.Single(RouteTable.Routes, r => r.Endpoint.RoutePattern.RawText == route && r.Methods.Contains("GET"));
    }

    [Fact]
    public async Task Reads_as_each_account_that_is_signed_in_and_survives_a_read_that_fails()
    {
        var asked = new ConcurrentBag<(string? Email, string Query)>();
        await using var app = await AppWith(
            User("admin", UserRole.Admin),
            User("member", UserRole.Member),
            User("demo", UserRole.Demo),
            User("disabled", UserRole.Member, disabled: true),
            User("signed-out", UserRole.Member, revoked: true),
            User("expired", UserRole.Member, expired: true));
        app.MapGet("/overview", string () => throw new InvalidOperationException("no overview"));
        app.MapGet("/songs", (ICurrentUserAccessor user, HttpContext http) =>
        {
            asked.Add((user.User?.Email, http.Request.QueryString.Value!));
            return Results.Ok();
        });

        await app.WarmUpAsync();

        Assert.Equal(
            [("admin", "?includeDeleted=false"), ("member", "?includeDeleted=false")],
            asked.Order());
    }

    private static Session User(string name, UserRole role, bool disabled = false, bool revoked = false, bool expired = false) => new()
    {
        Id = Guid.NewGuid(),
        IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
        ExpiresAtUtc = DateTime.UtcNow.AddDays(expired ? -1 : 1),
        RevokedAtUtc = revoked ? DateTime.UtcNow : null,
        User = new User { Id = Guid.NewGuid(), Email = name, EmailNormalized = name, Role = role, IsDisabled = disabled },
    };

    private static async Task<WebApplication> AppWith(params Session[] sessions)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserAccessor, HttpContextCurrentUserAccessor>();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<MusicHoarderDbContext>(options => options.UseInMemoryDatabase(database));
        var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>();
        db.Sessions.AddRange(sessions);
        await db.SaveChangesAsync();
        return app;
    }
}
