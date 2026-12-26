using Microsoft.Extensions.DependencyInjection;

namespace MusicHoarder.Api.Tests;

/// <summary>Every scope is this same one: it answers with whichever given object is of the asked type, or null.</summary>
internal sealed class FixedScopeFactory(params object[] services) : IServiceScopeFactory, IServiceScope, IServiceProvider
{
    public IServiceScope CreateScope() => this;
    public IServiceProvider ServiceProvider => this;
    public object? GetService(Type serviceType) => Array.Find(services, serviceType.IsInstanceOfType);
    public void Dispose() { }
}
