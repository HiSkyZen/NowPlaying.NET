using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace NowPlaying.NET.Tray;

internal sealed class DebugLogBuffer : ILoggerProvider
{
    private const int MaximumLines = 1200;
    private readonly ConcurrentQueue<string> _lines = new();

    public event EventHandler? Changed;

    public ILogger CreateLogger(string categoryName) => new BufferLogger(this, categoryName);

    public IReadOnlyList<string> Snapshot() => _lines.ToArray();

    public void Clear()
    {
        while (_lines.TryDequeue(out _))
        {
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
    }

    private void Append(string category, LogLevel level, string message, Exception? exception)
    {
        var shortCategory = category.Split('.').LastOrDefault() ?? category;
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level,-11}] {shortCategory}: {message}";
        if (exception is not null)
        {
            line += Environment.NewLine + exception;
        }

        _lines.Enqueue(line);
        while (_lines.Count > MaximumLines && _lines.TryDequeue(out _))
        {
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class BufferLogger(DebugLogBuffer owner, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            owner.Append(categoryName, logLevel, formatter(state, exception), exception);
        }
    }
}
