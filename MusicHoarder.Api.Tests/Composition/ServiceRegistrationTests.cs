using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MusicHoarder.Api.Artwork;
using MusicHoarder.Api.Composition;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.Composition;

/// <summary>
/// Builds the API's real container, so a registration the container cannot construct fails here and
/// not on the first request or sweep that resolves it in production. An ambiguous constructor (two
/// public constructors the container could satisfy, as <see cref="ArtistImageService"/> once had) is
/// one such registration: the container only finds out when it first resolves the type.
/// </summary>
public sealed class ServiceRegistrationTests
{
    [Fact]
    public async Task Every_registered_service_can_be_constructed_by_the_container()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicEnricher:SourceDirectory"] = "/source",
            ["MusicEnricher:DestinationDirectory"] = "/dest",
        });
        builder.Services.AddMusicHoarderServices();
        var dbName = "service-registration-" + Guid.NewGuid();
        builder.Services.AddDbContext<MusicHoarderDbContext>(options => options.UseInMemoryDatabase(dbName));
        // ValidateOnBuild works out how to construct every registered service (constructor choice
        // included) without creating any; ValidateScopes catches a singleton holding a scoped one.
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateOnBuild = true;
            options.ValidateScopes = true;
        });

        await using var app = builder.Build();

        // Resolve the service that reached production with two constructors, as the prefetch
        // worker does.
        await using var scope = app.Services.CreateAsyncScope();
        Assert.IsType<ArtistImageService>(scope.ServiceProvider.GetRequiredService<IArtistImageService>());
    }
}
