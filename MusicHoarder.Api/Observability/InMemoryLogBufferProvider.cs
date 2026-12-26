using System.Collections.Concurrent;

namespace MusicHoarder.Api.Observability;

/// <summary>
/// ASP.NET Core <see cref="ILoggerProvider"/> that feeds redacted log records into the
/// bounded <see cref="InMemoryLogBuffer"/> for the admin diagnostics viewer and support bundles.
/// </summary>
public sealed class InMemoryLogBufferProvider : ILoggerProvider
{
    private readonly InMemoryLogBuffer _buffer;
    private readonly ConcurrentDictionary<string, BufferLogger> _loggers = new(StringComparer.Ordinal);

    public InMemoryLogBufferProvider(InMemoryLogBuffer buffer)
    {
        _buffer = buffer;
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new BufferLogger(name, _buffer));

    public void Dispose()
    {
        _loggers.Clear();
    }

    private sealed class BufferLogger(string categoryName, InMemoryLogBuffer buffer) : ILogger
    {
        private readonly bool _excluded = InMemoryLogBuffer.IsExcludedCategory(categoryName);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => !_excluded && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var message = formatter(state, exception);
            if (string.IsNullOrEmpty(message) && exception is null)
                return;

            buffer.Add(logLevel, categoryName, message, exception);
        }
    }
}
