using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Zion.AppGateway.Tests;

internal sealed class CollectingLoggerProvider(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new CollectingLogger(entries);

    public void Dispose()
    {
    }

    private sealed class CollectingLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
