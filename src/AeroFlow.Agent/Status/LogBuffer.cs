namespace AeroFlow.Agent.Status;

public sealed record LogLine(DateTimeOffset Time, string Level, string Category, string Message);

/// <summary>
/// Keeps the last log lines in memory for the status page (task 042): the agent has
/// no log file, and its console is not visible once it runs as a service. Takes the
/// same lines as the console, after the configured log level filter.
/// </summary>
public sealed class LogBuffer : ILoggerProvider
{
    public const int Capacity = 200;

    private readonly Lock _lock = new();
    private readonly Queue<LogLine> _lines = new();

    public ILogger CreateLogger(string categoryName) => new BufferLogger(this, categoryName);

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<LogLine> Lines()
    {
        lock (_lock)
        {
            return [.. _lines];
        }
    }

    public void Dispose()
    {
    }

    private void Add(LogLine line)
    {
        lock (_lock)
        {
            if (_lines.Count == Capacity)
            {
                _lines.Dequeue();
            }

            _lines.Enqueue(line);
        }
    }

    private sealed class BufferLogger(LogBuffer buffer, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            if (exception is not null)
            {
                message += $" ({exception.GetType().Name}: {exception.Message})";
            }

            buffer.Add(new LogLine(DateTimeOffset.UtcNow, logLevel.ToString(), category, message));
        }
    }
}
