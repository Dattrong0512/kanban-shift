using System.Net;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Tests;

/// <summary>M7 hardening: startup failure messages, redacted file log, native SQLite probe.</summary>
public class DiagnosticsTest
{
    [Fact]
    public void Native_library_failures_get_a_temp_and_antivirus_hint()
    {
        using var dir = new TempDir();
        var ex = new TypeInitializationException("SQLitePCL.raw", new DllNotFoundException("Unable to load DLL 'e_sqlite3'"));

        var report = StartupFailure.Describe(new AggregateException(ex), dir.AppPaths);

        Assert.Equal(StartupFailureKind.NativeLibrary, report.Kind);
        Assert.Contains("e_sqlite3.dll", report.Message, StringComparison.Ordinal);
        Assert.Contains("DOTNET_BUNDLE_EXTRACT_BASE_DIR", report.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void Data_folder_database_and_unknown_failures_are_told_apart()
    {
        using var dir = new TempDir();

        var folder = StartupFailure.Describe(new UnauthorizedAccessException("Access to the path is denied."), dir.AppPaths);
        var database = StartupFailure.Describe(new InvalidOperationException("migrate", new SqliteException("database disk image is malformed", 11)), dir.AppPaths);
        var other = StartupFailure.Describe(new InvalidOperationException("boom"), dir.AppPaths);

        Assert.Equal(StartupFailureKind.DataFolder, folder.Kind);
        Assert.Contains(dir.AppPaths.Root, folder.Hint, StringComparison.Ordinal);
        Assert.Equal(StartupFailureKind.Database, database.Kind);
        Assert.Contains(dir.AppPaths.Database, database.Hint, StringComparison.Ordinal);
        Assert.Equal(StartupFailureKind.Other, other.Kind);
        Assert.Contains("doctor", other.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_error_details_are_written_redacted()
    {
        using var dir = new TempDir();
        var key = "sk-ant-api03-" + new string('a', 40);

        var file = StartupFailure.WriteDetails(new InvalidOperationException($"bad key {key}"), dir.AppPaths, TimeProvider.System);

        Assert.NotNull(file);
        var text = File.ReadAllText(file);
        Assert.Contains("bad key", text, StringComparison.Ordinal);
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
    }

    [Fact]
    public void File_log_redacts_registered_secrets_and_keeps_fourteen_days()
    {
        using var dir = new TempDir();
        dir.AppPaths.EnsureCreated();
        for (var day = 1; day <= 20; day++)
        {
            File.WriteAllText(Path.Combine(dir.AppPaths.Logs, $"kanban-shift-2026-01-{day:00}.log"), "old");
        }

        File.WriteAllText(Path.Combine(dir.AppPaths.Logs, "startup-error-20260101-000000.log"), "kept");
        var redactor = new SecretRedactor();
        var secret = "registered-secret-value";
        redactor.Register(secret);

        using (var provider = new FileLoggerProvider(dir.AppPaths, redactor, TimeProvider.System))
        {
            provider.CreateLogger("KanbanShift.Test").LogWarning("token {Token} rejected", secret);
        }

        var logs = Directory.GetFiles(dir.AppPaths.Logs, "kanban-shift-*.log");
        Assert.Equal(FileLoggerProvider.RetainedFiles + 1, logs.Length);
        Assert.DoesNotContain(logs, f => f.EndsWith("2026-01-06.log", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(dir.AppPaths.Logs, "startup-error-20260101-000000.log")));
        var today = File.ReadAllText(Path.Combine(dir.AppPaths.Logs, $"kanban-shift-{DateTime.Now:yyyy-MM-dd}.log"));
        Assert.Contains("warn KanbanShift.Test: token [REDACTED] rejected", today, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, today, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auth_tokens_cookies_and_csrf_never_reach_any_log()
    {
        var captured = new CapturingLoggerProvider();
        string token;
        string cookie;
        string csrf;
        string files;
        await using (var f = await HostFixture.StartAsync(s => s.AddSingleton<ILoggerProvider>(captured)))
        {
            (cookie, csrf) = await f.LoginAsync();
            token = f.IssueToken();
            using var c = f.Client();
            using (var res = await c.SendAsync(f.Post("/api/auth/exchange", new { token = token + "x" })))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            }

            using (var res = await c.SendAsync(f.Post("/api/auth/exchange", new { token }, origin: "http://evil.example")))
            {
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            }

            using var bad = new HttpRequestMessage(HttpMethod.Get, "/api/auth/session");
            bad.Headers.Add("Cookie", cookie + "tampered");
            bad.Headers.Add("Authorization", "Bearer " + token);
            using (await c.SendAsync(bad))
            {
            }

            // A direct attempt to log the token is masked in the file log (registered with the redactor).
            f.App.Services.GetRequiredService<ILoggerFactory>().CreateLogger("KanbanShift.Test").LogWarning("bootstrap {Token}", token);
            var logDir = f.App.Services.GetRequiredService<KanbanShift.Infrastructure.AppPaths>().Logs;
            files = string.Concat(Directory.GetFiles(logDir).Select(ReadShared));
        }

        Assert.Contains("bootstrap [REDACTED]", files, StringComparison.Ordinal);
        var cookieValue = cookie[(cookie.IndexOf('=', StringComparison.Ordinal) + 1)..];
        foreach (var secret in new[] { token, cookieValue, csrf })
        {
            Assert.DoesNotContain(secret, files, StringComparison.Ordinal);
            Assert.DoesNotContain(captured.Lines, l => l.Contains(secret, StringComparison.Ordinal) && !l.StartsWith("KanbanShift.Test", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Exe_that_cannot_start_explains_why_and_exits_with_an_error_code()
    {
        using var dir = new TempDir();
        var blocker = Path.Combine(dir.Path, "not-a-folder");
        File.WriteAllText(blocker, "a file where the data folder should be");
        var start = new System.Diagnostics.ProcessStartInfo(AppExe(), "--no-browser")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.Environment["KANBANSHIFT_HOME"] = Path.Combine(blocker, "home");
        start.Environment["KANBANSHIFT_INSTANCE"] = "test-" + Guid.NewGuid().ToString("N")[..10];

        using var process = System.Diagnostics.Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, process.ExitCode);
        Assert.Contains("could not write to its data folder", await stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Bundled_sqlite_loads_with_fts5()
    {
        var probe = SqliteProbe.Run();

        Assert.True(probe.Ok, probe.Error);
        Assert.True(probe.Fts5);
        Assert.False(string.IsNullOrEmpty(probe.Version));
    }

    /// <summary>The app's own build output (the copy in the test folder shares the test's deps.json and cannot start).</summary>
    private static string AppExe()
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        var tfm = bin.Parent!.Name;
        var configuration = bin.Parent.Parent!.Name;
        var root = bin;
        while (!File.Exists(Path.Combine(root.FullName, "kanban-shift.slnx")))
        {
            root = root.Parent!;
        }

        return Path.Combine(root.FullName, "src", "KanbanShift", "bin", configuration, tfm, bin.Name, "kanban-shift.exe");
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._lines)
                {
                    owner._lines.Add($"{category} {formatter(state, exception)} {exception}");
                }
            }
        }
    }
}
