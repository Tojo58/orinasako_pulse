using Microsoft.Extensions.Logging;

namespace Orinasako.Pulse.Service;

internal sealed class PulseFileLoggerProvider : ILoggerProvider
{
    private const long MaximumLogBytes = 5 * 1024 * 1024;
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OrinasakoPulse", "logs", "agent.log");
    private readonly object _gate = new();
    private bool _disposed;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);
    public void Dispose() => _disposed = true;

    public IReadOnlyList<string> ReadLast(int requestedLines)
    {
        var count = Math.Clamp(requestedLines, 1, 200);
        lock (_gate)
        {
            if (!File.Exists(_path)) return [];
            return SelectLines(File.ReadLines(_path), count, MaximumReturnedBytes);
        }
    }

    // JSON escaping can expand non-ASCII text up to six times, so the raw budget stays well under the IPC frame limit.
    private const int MaximumReturnedBytes = 128 * 1024;
    private const int MaximumLineCharacters = 1000;

    /// <summary>Keeps the last <paramref name="count"/> lines, each truncated, within a raw byte budget.</summary>
    internal static IReadOnlyList<string> SelectLines(IEnumerable<string> lines, int count, int maximumBytes)
    {
        var last = lines.TakeLast(count).Select(static line => line.Length <= MaximumLineCharacters ? line : line[..MaximumLineCharacters]).ToList();
        var kept = new List<string>();
        var used = 0;
        for (var index = last.Count - 1; index >= 0; index--)
        {
            used += System.Text.Encoding.UTF8.GetByteCount(last[index]);
            if (used > maximumBytes) break;
            kept.Add(last[index]);
        }
        kept.Reverse();
        return kept;
    }

    private void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            if (File.Exists(_path) && new FileInfo(_path).Length > MaximumLogBytes)
            {
                var previous = _path + ".1";
                if (File.Exists(previous)) File.Delete(previous);
                File.Move(_path, previous);
            }
            var safeException = exception is null ? string.Empty :
                $" | exception={exception.GetType().Name} hresult=0x{exception.HResult:X8}";
            var line = $"{DateTimeOffset.UtcNow:O} [{level}] {category} event={eventId.Id} {message}{safeException}{Environment.NewLine}";
            File.AppendAllText(_path, line);
        }
    }

    private sealed class FileLogger(PulseFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) owner.Write(category, logLevel, eventId, formatter(state, null), exception);
        }
    }
}
