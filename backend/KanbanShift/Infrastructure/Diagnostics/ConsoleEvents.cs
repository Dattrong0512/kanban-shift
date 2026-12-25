using System.Globalization;
using KanbanShift.Infrastructure.Redaction;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Diagnostics;

/// <summary>
/// Shows only what a user needs in the terminal: events (<see cref="Category"/>) and errors, one line each.
/// The daily log file keeps every message with its details.
/// </summary>
internal sealed class ConsoleEventsProvider(SecretRedactor redactor, TimeProvider time, TextWriter? output = null) : ILoggerProvider
{
    internal const string Category = "KanbanShift.Events";

    public ILogger CreateLogger(string categoryName) => new EventLogger(this, categoryName == Category);

    public void Dispose()
    {
    }

    private void Write(string text)
    {
        var line = redactor.Redact(text).ReplaceLineEndings(" ");
        try
        {
            (output ?? Console.Out).WriteLine($"{time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {line}");
        }
        catch (IOException)
        {
            // The terminal was closed. The log file still has the message.
        }
    }

    private sealed class EventLogger(ConsoleEventsProvider provider, bool isEvent) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= (isEvent ? LogLevel.Information : LogLevel.Error);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write((logLevel >= LogLevel.Error ? "Error: " : "") + formatter(state, exception));
            }
        }
    }
}
