using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MusicHoarder.Api.Auth;

namespace MusicHoarder.Api.Persistence;

/// <summary>
/// Request-scoped <see cref="IDbContextFactory{TContext}"/> that constructs isolated
/// <see cref="MusicHoarderDbContext"/> instances while preserving the current request's
/// <see cref="ICurrentUserAccessor"/> (per-user global query filters) and
/// <see cref="ISecretColumnProtector"/>. Used by endpoints that fan out read queries across
/// concurrent tasks without sharing a single <see cref="DbContext"/> instance.
/// </summary>
public sealed class ScopedMusicHoarderDbContextFactory : IDbContextFactory<MusicHoarderDbContext>
{
    private readonly DbContextOptions<MusicHoarderDbContext> _options;
    private readonly ICurrentUserAccessor? _currentUser;
    private readonly ISecretColumnProtector? _secretProtector;

    [ActivatorUtilitiesConstructor]
    public ScopedMusicHoarderDbContextFactory(
        DbContextOptions<MusicHoarderDbContext> options,
        ICurrentUserAccessor currentUser,
        ISecretColumnProtector secretProtector)
    {
        _options = options;
        _currentUser = currentUser;
        _secretProtector = secretProtector;
    }

    public ScopedMusicHoarderDbContextFactory(
        DbContextOptions<MusicHoarderDbContext> options,
        ICurrentUserAccessor? currentUser = null)
    {
        _options = options;
        _currentUser = currentUser;
    }

    public MusicHoarderDbContext CreateDbContext() =>
        (_currentUser, _secretProtector) switch
        {
            (not null, not null) => new MusicHoarderDbContext(_options, _currentUser, _secretProtector),
            (not null, null) => new MusicHoarderDbContext(_options, _currentUser),
            _ => new MusicHoarderDbContext(_options),
        };
}
