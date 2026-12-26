using Microsoft.Extensions.Options;

namespace MusicHoarder.Api.Tests;

/// <summary>An options monitor whose current value a test replaces, as a configuration reload would.</summary>
internal sealed class MutableOptionsMonitor<T>(T value) : IOptionsMonitor<T>, IOptions<T>
    where T : class
{
    public T CurrentValue { get; set; } = value;
    public T Value => CurrentValue;
    public T Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
