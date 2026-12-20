using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using KanbanShift.Infrastructure.Redaction;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Diagnostics;

/// <summary>
/// Daily log file in <c>logs\kanban-shift-yyyy-MM-dd.log</c>, every line passed through <see cref="SecretRedactor"/> (D12).
/// Keeps the last <see cref="RetainedFiles"/> files. Writes are serialized; a write failure never breaks the app.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    public const int RetainedFiles = 14;
    private const string Prefix = "kanban-shift-";

    private readonly string _directory;
    private readonly SecretRedactor _redactor;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private StreamWriter? _writer;
    private string? _currentDay;
    private bool _disposed;

    public FileLoggerProvider(AppPaths paths, SecretRedactor redactor, TimeProvider time)
    {
        _directory = paths.Logs;
        _redactor = redactor;
        _time = time;
        PruneOldFiles(_directory);
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var now = _time.GetLocalNow();
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ')
            .Append(Level(level))
            .Append(' ')
            .Append(category)
            .Append(": ")
            .Append(message);
        if (exception is not null)
        {
            line.AppendLine().Append(exception);
        }

        var text = _redactor.Redact(line.ToString());
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                WriterFor(now).WriteLine(text);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the app down (disk full, folder removed, file locked by a scanner).
                _writer = null;
                _currentDay = null;
            }
        }
    }

    private StreamWriter WriterFor(DateTimeOffset now)
    {
        var day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (_writer is not null && _currentDay == day)
        {
            return _writer;
        }

        _writer?.Dispose();
        Directory.CreateDirectory(_directory);
        var stream = new FileStream(Path.Combine(_directory, Prefix + day + ".log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
        _currentDay = day;
        return _writer;
    }

    /// <summary>Delete all but the newest <see cref="RetainedFiles"/> daily files.</summary>
    public static void PruneOldFiles(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            var old = Directory.GetFiles(directory, Prefix + "*.log")
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
                .Skip(RetainedFiles);
            foreach (var file in old)
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    private static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace => "trce",
        LogLevel.Debug => "dbug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "fail",
        LogLevel.Critical => "crit",
        _ => "none",
    };

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            provider.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
