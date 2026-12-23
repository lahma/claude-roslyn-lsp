using Microsoft.Extensions.Logging;

namespace ClaudeRoslynLsp.Tests.Testing;

/// <summary>A logger that keeps every line it was given, for a test about what a log line says.</summary>
internal sealed class RecordingLogger : ILogger
{
    private readonly Lock _lock = new();
    private readonly List<(LogLevel Level, string Text)> _records = [];

    /// <summary>The rendered lines so far, in order.</summary>
    internal IReadOnlyList<(LogLevel Level, string Text)> Records
    {
        get
        {
            lock (_lock)
            {
                return [.. _records];
            }
        }
    }

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <inheritdoc />
    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_lock)
        {
            _records.Add((logLevel, formatter(state, exception)));
        }
    }
}
