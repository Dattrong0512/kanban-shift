using System.Globalization;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Redaction;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Infrastructure.Diagnostics;

public enum StartupFailureKind
{
    NativeLibrary,
    DataFolder,
    Database,
    Other,
}

public sealed record StartupFailureReport(StartupFailureKind Kind, string Message, string Hint);

/// <summary>
/// Turns an exception thrown before the server is up into a clear message and a hint (D31: native extraction
/// failures must never crash silently), and writes the details to <c>logs\startup-error-*.log</c>.
/// </summary>
public static class StartupFailure
{
    public static StartupFailureReport Describe(Exception ex, AppPaths paths)
    {
        var chain = Chain(ex).ToList();
        if (chain.Any(e => e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException))
        {
            return new StartupFailureReport(StartupFailureKind.NativeLibrary,
                "KanbanShift could not load its bundled SQLite library (e_sqlite3.dll).",
                "The library is unpacked to %TEMP%\\.net\\kanban-shift\\ on first start. Check that TEMP is writable and that "
                + "antivirus did not quarantine the file, then start again. To unpack elsewhere, set DOTNET_BUNDLE_EXTRACT_BASE_DIR "
                + "to a writable folder.");
        }

        var sqlite = chain.OfType<SqliteException>().FirstOrDefault();
        if (sqlite is not null)
        {
            return new StartupFailureReport(StartupFailureKind.Database,
                $"KanbanShift could not open its database ({sqlite.Message.TrimEnd('.')}).",
                $"Database: {paths.Database}. Close other copies of KanbanShift and any tool holding the file. If it is damaged, "
                + "move it aside to start fresh (projects and tickets will need to be added again).");
        }

        var io = chain.FirstOrDefault(e => e is UnauthorizedAccessException or IOException);
        if (io is not null)
        {
            return new StartupFailureReport(StartupFailureKind.DataFolder,
                $"KanbanShift could not write to its data folder ({io.Message.TrimEnd('.')}).",
                $"Data folder: {paths.Root}. Check that it exists and is writable, or set KANBANSHIFT_HOME to another folder.");
        }

        return new StartupFailureReport(StartupFailureKind.Other,
            $"KanbanShift could not start: {ex.Message}",
            "Run `kanban-shift doctor` to check this machine.");
    }

    /// <summary>Writes the redacted details; returns the file path, or null when even that is impossible.</summary>
    public static string? WriteDetails(Exception ex, AppPaths paths, TimeProvider time)
    {
        try
        {
            Directory.CreateDirectory(paths.Logs);
            var stamp = time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var file = Path.Combine(paths.Logs, $"startup-error-{stamp}.log");
            var text = $"KanbanShift {AppInfo.Version} failed to start at {time.GetLocalNow():O}{Environment.NewLine}"
                + $"OS: {Environment.OSVersion}{Environment.NewLine}{Environment.NewLine}{ex}";
            File.WriteAllText(file, new SecretRedactor().Redact(text));
            return file;
        }
        catch (Exception write) when (write is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            yield return e;
            if (e is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions.SelectMany(Chain))
                {
                    yield return inner;
                }
            }
        }
    }
}
