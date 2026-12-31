using System.Collections.Concurrent;
using Eventuous.SqlServer;
using Microsoft.Extensions.Logging;

namespace Eventuous.Tests.SqlServer.Store;

/// <summary>
/// Collects log entries, both as a logger factory and as a schema logger
/// </summary>
sealed class LogCollector : ILoggerFactory, ILogger<Schema> {
    public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

    public string[] Messages(LogLevel level) => [.. Entries.Where(x => x.Level == level).Select(x => x.Message)];

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider) { }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Entries.Enqueue((logLevel, formatter(state, exception), exception));

    public void Dispose() { }
}
