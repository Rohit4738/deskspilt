using System.Text;
using System.Text.Json;
using DeskSplit.Core.Contracts;
using DeskSplit.Core.Storage;

namespace DeskSplit.Core.Logging;

/// <summary>
/// Thread-safe, non-throwing JSON-lines file logger writing strictly to
/// DeskSplit's local logs directory (%LocalAppData%\DeskSplit\logs\desksplit.log by default).
/// </summary>
public sealed class FileDeskSplitLogger : IDeskSplitLogger
{
    private const string LogFileName = "desksplit.log";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly object _syncRoot = new();
    private readonly string _logFilePath;

    /// <summary>
    /// Directory where log files are stored.
    /// </summary>
    public string LogDirectory { get; }

    /// <summary>
    /// Initializes a file logger inside <paramref name="baseDirectory"/> or <see cref="DeskSplitPaths.DefaultDataDirectory"/>.
    /// </summary>
    public FileDeskSplitLogger(string? baseDirectory = null)
    {
        LogDirectory = DeskSplitPaths.GetLogsDirectory(baseDirectory);
        _logFilePath = Path.Combine(LogDirectory, LogFileName);
    }

    /// <summary>
    /// Writes an informational log entry.
    /// </summary>
    public void Info(string category, string message) =>
        WriteEntry("INFO", category, message, exception: null);

    /// <summary>
    /// Writes a warning log entry.
    /// </summary>
    public void Warning(string category, string message) =>
        WriteEntry("WARN", category, message, exception: null);

    /// <summary>
    /// Writes an error log entry with optional exception summary.
    /// </summary>
    public void Error(string category, string message, Exception? ex = null) =>
        WriteEntry("ERROR", category, message, ex);

    /// <summary>
    /// Returns up to <paramref name="maxCount"/> most recent log entries, ordered newest-first.
    /// </summary>
    public IReadOnlyList<LogEntry> GetRecentEntries(int maxCount = 200)
    {
        if (maxCount <= 0)
        {
            return Array.Empty<LogEntry>();
        }

        lock (_syncRoot)
        {
            try
            {
                if (!File.Exists(_logFilePath))
                {
                    return Array.Empty<LogEntry>();
                }

                var entries = new List<LogEntry>();
                using var stream = new FileStream(_logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    LogEntry? entry = TryParseLine(line);
                    if (entry is not null)
                    {
                        entries.Add(entry);
                    }
                }

                if (entries.Count == 0)
                {
                    return Array.Empty<LogEntry>();
                }

                int skip = Math.Max(0, entries.Count - maxCount);
                List<LogEntry> recent = entries.GetRange(skip, entries.Count - skip);
                recent.Reverse();
                return recent;
            }
            catch
            {
                // Logging reads must never crash the application.
                return Array.Empty<LogEntry>();
            }
        }
    }

    private void WriteEntry(string level, string category, string message, Exception? exception)
    {
        var entry = new LogEntry(
            TimestampUtc: DateTimeOffset.UtcNow,
            Level: level,
            Category: string.IsNullOrWhiteSpace(category) ? "General" : category,
            Message: message ?? string.Empty,
            ExceptionSummary: exception is null ? null : $"{exception.GetType().Name}: {exception.Message}");

        lock (_syncRoot)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                string serializedLine = JsonSerializer.Serialize(entry, JsonOptions);

                using var stream = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.WriteLine(serializedLine);
            }
            catch
            {
                // Logging must never throw if disk access fails.
            }
        }
    }

    private static LogEntry? TryParseLine(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<LogEntry>(line, JsonOptions);
        }
        catch
        {
            // Fall back cleanly if an unformatted line was written manually.
            return new LogEntry(
                TimestampUtc: DateTimeOffset.MinValue,
                Level: "INFO",
                Category: "Raw",
                Message: line);
        }
    }
}
