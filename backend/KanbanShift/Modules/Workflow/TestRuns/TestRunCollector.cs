using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow.TestRuns;

internal enum ReportKind
{
    Playwright,
    Trx,
    File,
}

/// <summary>Which report to read after the command. <paramref name="Added"/>: KanbanShift added options to get it.</summary>
internal sealed record ReportPlan(ReportKind Kind, DateTime StartedUtc, bool Added);

/// <summary>
/// D34: gets single tests and evidence out of an approved command. The approved text always stays; options are only appended for runners
/// that support them. The exit code alone decides whether a command passed, so nothing here can turn a failure into a pass.
/// </summary>
internal sealed partial class TestRunCollector(
    EvidencePaths evidencePaths,
    SqliteDatabase db,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<TestRunCollector> log) : ITestRunCollector
{
    internal const int MaxCases = 5_000;
    private const int MaxEvidence = 5_000;
    private const int MaxEvidencePerCase = 24;
    private const int MaxText = 8_000;
    private const int MaxValue = 4_000;
    private const int MaxName = 500;
    private const int MaxLog = 64_000;
    private const long MaxReportBytes = 64L * 1024 * 1024;
    private const long MaxCopiedFileBytes = 100L * 1024 * 1024;
    private const int MaxReportFiles = 200;

    /// <summary>What a test sees when it starts a trace itself while KanbanShift records one.</summary>
    private const string OwnTraceError = "Tracing has been already started";

    public Task<PreparedTestCommand> PrepareAsync(TestRunContext run, VerificationCommandDto command, int index, CancellationToken ct)
    {
        var evidence = Path.Combine(run.EvidenceRoot, index.ToString(CultureInfo.InvariantCulture));
        var plain = new PreparedTestCommand(command.Command, null, evidence);
        try
        {
            return Task.FromResult(Prepare(run, command, plain));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log.LogWarning(ex, "Test evidence could not be prepared for {Name}.", command.Name);
            return Task.FromResult(plain with { Note = "The evidence folder could not be prepared, so the command ran as it is." });
        }
    }

    private PreparedTestCommand Prepare(TestRunContext run, VerificationCommandDto command, PreparedTestCommand plain)
    {
        var started = time.GetUtcNow().UtcDateTime;
        var ownReport = command.ReportPath is null ? null : new ReportPlan(ReportKind.File, started, false);
        if (!PathContainment.TryResolveInsideRoot(run.Workspace, command.Cwd.Length == 0 ? "." : command.Cwd, out var directory) || !Directory.Exists(directory))
        {
            return plain;
        }

        var info = TestCommandLine.Inspect(command.Command, run.Workspace, directory);
        // The shell would read these characters in the path as a variable or a command.
        if (info.Runner == TestRunner.Other || plain.EvidenceDirectory.IndexOfAny(OperatingSystem.IsWindows() ? ['%'] : ['$', '`', '"', '\\']) >= 0)
        {
            return plain with { Report = ownReport, Note = ownReport is null ? info.Note : null };
        }

        if (info.Runner == TestRunner.DotnetTest)
        {
            if (ownReport is not null)
            {
                return plain with { Report = ownReport };
            }

            Directory.CreateDirectory(plain.EvidenceDirectory);
            return plain with
            {
                CommandLine = $"{command.Command} --logger trx --results-directory \"{plain.EvidenceDirectory}\"",
                Report = new ReportPlan(ReportKind.Trx, started, true),
            };
        }

        var config = PlaywrightConfigWriter.Write(plain.EvidenceDirectory, info, run.Settings.EvidenceMode);
        var line = $"{command.Command}{info.Separator}--config \"{config}\"";
        Dictionary<string, string>? environment = null;
        if (info.Reporter is { } reporter)
        {
            // A reporter option on the command replaces the reporters of the config, also the added one.
            line += reporter.Split(',').Contains("json") ? "" : $" --reporter={reporter},json";
            environment = new Dictionary<string, string>
            {
                ["PLAYWRIGHT_JSON_OUTPUT_NAME"] = Path.Combine(plain.EvidenceDirectory, PlaywrightConfigWriter.ReportFile),
            };
        }

        return plain with
        {
            CommandLine = line,
            Environment = environment,
            Report = new ReportPlan(ReportKind.Playwright, started, true),
        };
    }

    public async Task<CollectedTests> CollectAsync(TestRunContext run, VerificationCommandDto command, PreparedTestCommand prepared, string output,
        CancellationToken ct)
    {
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return await ReadAsync(run, command, prepared, kept, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            kept.Clear();
            throw;
        }
        catch (Exception ex) when (ex is TestReportException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
            or InvalidOperationException or ArgumentException or NotSupportedException or RegexMatchTimeoutException)
        {
            log.LogWarning(ex, "The test report of {Name} could not be read.", command.Name);
            kept.Clear();
            return NoTests(prepared, ex is TestReportException ? ex.Message : "The test report could not be read.");
        }
        finally
        {
            // Raw reports are not redacted and are not needed any more.
            DeleteOthers(prepared.EvidenceDirectory, kept);
        }
    }

    private static CollectedTests NoTests(PreparedTestCommand prepared, string? note) => CollectedTests.Empty with
    {
        Summary = note is null ? null : new TestSummaryDto(0, 0, 0, 0, 0) { Notes = [note] },
        RunUnchanged = prepared.Report is { Added: true },
    };

    private async Task<CollectedTests> ReadAsync(TestRunContext run, VerificationCommandDto command, PreparedTestCommand prepared, HashSet<string> kept,
        CancellationToken ct)
    {
        if (prepared.Report is not { } plan)
        {
            return NoTests(prepared, prepared.Note);
        }

        var notes = new List<string>();
        var browsers = new Dictionary<string, string>(StringComparer.Ordinal);
        List<ParsedTest> parsed;
        switch (plan.Kind)
        {
            case ReportKind.Playwright:
                using (var stream = OpenReport(Path.Combine(prepared.EvidenceDirectory, PlaywrightConfigWriter.ReportFile)))
                {
                    parsed = PlaywrightReportReader.Read(stream);
                }

                if (!ReadInfo(prepared.EvidenceDirectory, browsers))
                {
                    notes.Add("No video: Playwright's ffmpeg is not installed. Run npx playwright install ffmpeg.");
                }

                break;
            case ReportKind.Trx:
                parsed = ReadXmlFiles([.. Files(prepared.EvidenceDirectory).Where(f => f.EndsWith(".trx", StringComparison.OrdinalIgnoreCase))]);
                break;
            default:
                parsed = ReadXmlFiles(FindReportFiles(run, command, plan, notes));
                break;
        }

        ct.ThrowIfCancellationRequested();
        if (parsed.Count == 0)
        {
            return NoTests(prepared, notes.Count > 0 ? notes[0] : "The report has no tests in it.");
        }

        var summary = new TestSummaryDto(parsed.Count(t => t.Status == ParsedTest.Passed), parsed.Count(t => t.Status == ParsedTest.Failed),
            parsed.Count(t => t.Status == ParsedTest.Flaky), parsed.Count(t => t.Status == ParsedTest.Skipped), Math.Min(parsed.Count, MaxCases));
        if (parsed.Count > MaxCases)
        {
            notes.Add($"Only {MaxCases} of {parsed.Count} tests are stored, failed tests first.");
        }

        // Failed tests first, so a limit never hides one while a passed test is kept. The order within a group stays.
        var ordered = parsed.OrderBy(t => Rank(t.Status)).Take(MaxCases).ToList();
        if (plan.Added && ordered.Any(t => t.Status == ParsedTest.Failed && t.Error?.Contains(OwnTraceError, StringComparison.Ordinal) == true))
        {
            return NoTests(prepared, "A test records its own trace, which clashes with test evidence. The command ran again as it is.");
        }

        var keys = Keys(ordered, run.Workspace);
        var failedKeys = keys.Where((_, i) => ordered[i].Status == ParsedTest.Failed).ToHashSet(StringComparer.Ordinal);
        var regressions = failedKeys.Count == 0
            ? []
            : await TestReportQueries.PassedLastTimeAsync(db, run.TicketId, run.ResultId, command.Name, failedKeys, ct).ConfigureAwait(false);
        var cases = new List<TestCaseRecord>(ordered.Count);
        var evidenceCount = 0;
        var evidenceLeftOut = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var test = ordered[i];
            var evidence = KeepEvidence(run, prepared.EvidenceDirectory, test, Math.Min(MaxEvidencePerCase, MaxEvidence - evidenceCount), kept, out var leftOut);
            evidenceCount += evidence.Count;
            evidenceLeftOut += leftOut;
            cases.Add(new TestCaseRecord(new TestCaseDto(
                Ulid.NewUlid(time.GetUtcNow()),
                keys[i],
                Text(test.Title, MaxName),
                Optional(test.Suite, MaxName),
                Optional(Relative(run.Workspace, test.File), MaxName),
                test.Line,
                Browser(test.Project, browsers, plan.Kind),
                test.Status,
                test.Status == ParsedTest.Failed && regressions.Contains(keys[i]),
                (long)Math.Min(test.DurationMs, long.MaxValue / 2d),
                test.Retries,
                Optional(test.Expected, MaxValue),
                Optional(test.Actual, MaxValue),
                Optional(test.Error, MaxText),
                [.. test.Steps.Select(s => Text(s, 200))],
                Criteria(test))
            {
                CommandName = command.Name,
            }, evidence));
        }

        if (evidenceLeftOut > 0)
        {
            notes.Add($"{evidenceLeftOut} evidence files were not kept: too many or too large.");
        }

        return new CollectedTests(cases, [])
        {
            Summary = summary with
            {
                Browsers = [.. cases.Select(c => c.Case.Browser).OfType<string>().Distinct(StringComparer.Ordinal).Take(8)],
                Notes = notes,
            },
        };
    }

    private static int Rank(string status) => status switch
    {
        ParsedTest.Failed => 0,
        ParsedTest.Flaky => 1,
        ParsedTest.Passed => 2,
        _ => 3,
    };

    private static FileStream OpenReport(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            throw new TestReportException("The command left no test report.");
        }

        if (file.Length > MaxReportBytes)
        {
            throw new TestReportException($"The test report is larger than {MaxReportBytes / 1024 / 1024} MB, so single tests are not shown.");
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static List<ParsedTest> ReadXmlFiles(List<string> files)
    {
        if (files.Count == 0)
        {
            throw new TestReportException("The command left no test report.");
        }

        var tests = new List<ParsedTest>();
        foreach (var file in files)
        {
            using var stream = OpenReport(file);
            tests.AddRange(XmlReportReader.Read(stream));
        }

        return tests;
    }

    /// <summary>The user's report path or pattern, relative to the command's folder. Files from an earlier run do not count.</summary>
    private static List<string> FindReportFiles(TestRunContext run, VerificationCommandDto command, ReportPlan plan, List<string> notes)
    {
        if (!PathContainment.TryResolveInsideRoot(run.Workspace, command.Cwd.Length == 0 ? "." : command.Cwd, out var directory))
        {
            throw new TestReportException("The report path is outside the workspace.");
        }

        var pattern = command.ReportPath!.Replace('\\', '/');
        IEnumerable<string> found = pattern.Contains('*', StringComparison.Ordinal)
            ? new Matcher(StringComparison.OrdinalIgnoreCase).AddInclude(pattern)
                .Execute(new DirectoryInfoWrapper(new DirectoryInfo(directory))).Files.Select(f => f.Path)
            : [pattern];
        var files = new List<string>();
        var old = 0;
        foreach (var candidate in found.Take(MaxReportFiles))
        {
            if (!PathContainment.TryResolveInsideRoot(run.Workspace, Path.Combine(directory, candidate), out var full, allowRoot: false) || !File.Exists(full))
            {
                continue;
            }

            // Written before the command started: an old result must never be shown as this run's.
            if (File.GetLastWriteTimeUtc(full) < plan.StartedUtc.AddMilliseconds(-50))
            {
                old++;
                continue;
            }

            files.Add(full);
        }

        if (old > 0)
        {
            notes.Add($"{old} report {(old == 1 ? "file was" : "files were")} not written by this run and left out.");
        }

        if (files.Count == 0)
        {
            throw new TestReportException(old > 0
                ? $"The report {command.ReportPath} is from an earlier run, so single tests are not shown."
                : $"The command left no report at {command.ReportPath}.");
        }

        return files;
    }

    /// <summary>Reads what the generated config noted. False when video could not be recorded.</summary>
    private static bool ReadInfo(string evidenceDirectory, Dictionary<string, string> browsers)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(evidenceDirectory, PlaywrightConfigWriter.InfoFile)));
            foreach (var project in doc.RootElement.GetProperty("projects").EnumerateArray())
            {
                browsers[project.GetProperty("name").GetString() ?? ""] = (project.GetProperty("channel").GetString(), project.GetProperty("browser").GetString()) switch
                {
                    ({ } channel, _) when channel.StartsWith("msedge", StringComparison.Ordinal) => "Edge",
                    ({ } channel, _) when channel.StartsWith("chrome", StringComparison.Ordinal) => "Chrome",
                    (_, "firefox") => "Firefox",
                    (_, "webkit") => "WebKit",
                    _ => "Chromium",
                };
            }

            return doc.RootElement.GetProperty("video").GetBoolean();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return true;
        }
    }

    private string? Browser(string? project, Dictionary<string, string> browsers, ReportKind kind)
    {
        if (kind != ReportKind.Playwright)
        {
            return null;
        }

        var browser = browsers.GetValueOrDefault(project ?? "");
        if (string.IsNullOrEmpty(project))
        {
            return browser;
        }

        // --browser on the command makes projects the config does not know.
        return browser is null || string.Equals(browser, project, StringComparison.OrdinalIgnoreCase)
            ? browser ?? char.ToUpperInvariant(project[0]) + Text(project, 60)[1..]
            : $"{Text(project, 60)} ({browser})";
    }

    /// <summary>The same test keeps its key between runs, also when its line changes.</summary>
    private string Key(ParsedTest test, string workspace)
    {
        var key = Text(string.Join('|', test.Project, test.IsFileKnown ? Relative(workspace, test.File) : "", test.Suite, test.Title), int.MaxValue);
        return key.Length <= MaxName ? key : key[..(MaxName - 65)] + "~" + StepContracts.Hash(key);
    }

    /// <summary>One key per test. Tests that share everything (repeated or generated ones) get a number.</summary>
    private List<string> Keys(List<ParsedTest> tests, string workspace)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var keys = new List<string>(tests.Count);
        foreach (var test in tests)
        {
            var key = Key(test, workspace);
            var repeat = seen[key] = seen.GetValueOrDefault(key) + 1;
            keys.Add(repeat == 1 ? key : $"{key}#{repeat}");
        }

        return keys;
    }

    /// <summary>"@AC-03" in a title or tag names criterion AC-3 (D30).</summary>
    private static List<string> Criteria(ParsedTest test) =>
        [.. test.Tags.Append(test.Title).Append(test.Suite ?? "")
            .SelectMany(t => CriterionTag().Matches(t))
            .Select(m => "AC-" + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture))
            .Distinct(StringComparer.Ordinal).Take(20)];

    /// <summary>A path inside the workspace becomes relative to it; any other path keeps only its file name.</summary>
    private static string? Relative(string workspace, string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return null;
        }

        return PathContainment.TryResolveInsideRoot(workspace, file, out var full, allowRoot: false)
            ? Path.GetRelativePath(workspace, full).Replace('\\', '/')
            : file[(file.LastIndexOfAny(['\\', '/']) + 1)..];
    }

    private string Text(string text, int limit)
    {
        // Redact before cutting, so a cut can never leave half a secret behind.
        var value = redactor.Redact(AssertionText.Clean(text));
        return value.Length <= limit ? value : value[..limit] + "…";
    }

    private string? Optional(string? text, int limit) => string.IsNullOrWhiteSpace(text) ? null : Text(text, limit);

    private List<TestEvidenceRecord> KeepEvidence(TestRunContext run, string directory, ParsedTest test, int limit, HashSet<string> kept, out int leftOut)
    {
        var records = new List<TestEvidenceRecord>();
        leftOut = 0;
        var attachments = test.Attachments.ToList();
        if (test.Log is { Length: > 0 } text)
        {
            attachments.Add(new ParsedAttachment("log.txt", null, System.Text.Encoding.UTF8.GetBytes(Text(text, MaxLog)), test.Retries));
        }

        foreach (var attachment in attachments)
        {
            if (records.Count >= limit)
            {
                leftOut++;
                continue;
            }

            if (KeepFile(run, directory, attachment) is not { } file)
            {
                leftOut++;
                continue;
            }

            kept.Add(file);
            var (kind, contentType) = EvidenceTypes.Of(file, attachment.Name);
            records.Add(new TestEvidenceRecord(kind, Label(attachment, kind, test.Retries), Path.GetRelativePath(evidencePaths.Root, file), contentType,
                new FileInfo(file).Length));
        }

        return records;
    }

    /// <summary>The file inside the evidence folder, or null when it must not or cannot be kept.</summary>
    private string? KeepFile(TestRunContext run, string directory, ParsedAttachment attachment)
    {
        try
        {
            if (attachment.Path is { } path)
            {
                if (PathContainment.TryResolveInsideRoot(directory, path, out var inside, allowRoot: false))
                {
                    return File.Exists(inside) ? inside : null;
                }

                // A report is only text: a path that points anywhere else on this computer is ignored.
                if (!PathContainment.TryResolveInsideRoot(run.Workspace, path, out var source, allowRoot: false)
                    || !EvidenceTypes.IsMedia(source) || !File.Exists(source) || new FileInfo(source).Length > MaxCopiedFileBytes)
                {
                    return null;
                }

                var copy = NewFile(directory, Path.GetExtension(source));
                File.Copy(source, copy);
                return copy;
            }

            var bytes = attachment.Body!;
            var file = NewFile(directory, Path.GetExtension(attachment.Name));
            File.WriteAllBytes(file, bytes);
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            log.LogDebug(ex, "An evidence file could not be kept.");
            return null;
        }
    }

    private static string NewFile(string directory, string extension)
    {
        var folder = Path.Combine(directory, "files");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, Ulid.NewUlid() + (SafeExtension().IsMatch(extension) ? extension.ToLowerInvariant() : ".bin"));
    }

    private string Label(ParsedAttachment attachment, string kind, int retries)
    {
        var name = Path.GetFileNameWithoutExtension(attachment.Name);
        var label = attachment.Name switch
        {
            "screenshot" => "Screenshot",
            "video" => "Video",
            "trace" => "Trace",
            "error-context" => "Page at the failure",
            "log.txt" => "Log",
            _ when name.EndsWith("-expected", StringComparison.Ordinal) => "Expected image",
            _ when name.EndsWith("-actual", StringComparison.Ordinal) => "Actual image",
            _ when name.EndsWith("-diff", StringComparison.Ordinal) => "Image difference",
            _ when kind == "screenshot" && name.Equals("before", StringComparison.OrdinalIgnoreCase) => "Before",
            _ when kind == "screenshot" && name.Equals("after", StringComparison.OrdinalIgnoreCase) => "After",
            _ => Text(name, 80),
        };
        return retries == 0 ? label : $"{label} (attempt {attachment.Attempt + 1})";
    }

    private static IEnumerable<string> Files(string directory) => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        })
        : [];

    private void DeleteOthers(string directory, HashSet<string> kept)
    {
        try
        {
            if (!Directory.Exists(directory) || !PathContainment.TryResolveInsideRoot(evidencePaths.Root, directory, out _, allowRoot: false))
            {
                return;
            }

            foreach (var file in Files(directory).Where(f => !kept.Contains(f)).ToList())
            {
                File.Delete(file);
            }

            var folders = Directory.EnumerateDirectories(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).OrderByDescending(d => d.Length).Append(directory).ToList();
            foreach (var folder in folders.Where(f => !Directory.EnumerateFileSystemEntries(f).Any()))
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A runner that was stopped can hold a file for a moment; what stays is small and has no row.
            log.LogWarning(ex, "Old report files could not be deleted.");
        }
    }

    [GeneratedRegex(@"@AC-0*([1-9]\d{0,5})\b", RegexOptions.IgnoreCase)]
    private static partial Regex CriterionTag();

    [GeneratedRegex(@"^\.[A-Za-z0-9]{1,8}$")]
    private static partial Regex SafeExtension();
}

/// <summary>Content types by file extension. What a report claims about a file is never trusted.</summary>
internal static class EvidenceTypes
{
    public const string Binary = "application/octet-stream";

    private static readonly Dictionary<string, (string Kind, string ContentType)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = ("screenshot", "image/png"),
        [".jpg"] = ("screenshot", "image/jpeg"),
        [".jpeg"] = ("screenshot", "image/jpeg"),
        [".webp"] = ("screenshot", "image/webp"),
        [".gif"] = ("screenshot", "image/gif"),
        [".webm"] = ("video", "video/webm"),
        [".mp4"] = ("video", "video/mp4"),
        [".txt"] = ("log", "text/plain"),
        [".log"] = ("log", "text/plain"),
        [".md"] = ("log", "text/plain"),
        [".zip"] = ("other", "application/zip"),
    };

    public static (string Kind, string ContentType) Of(string file, string name) => Path.GetExtension(file) is var extension
        && extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) && name == "trace"
        ? ("trace", "application/zip")
        : Known.GetValueOrDefault(extension, ("other", Binary));

    public static bool IsMedia(string file) => Known.TryGetValue(Path.GetExtension(file), out var type) && type.Kind is "screenshot" or "video";

    /// <summary>Only these are shown in the browser; everything else is a download.</summary>
    public static bool IsInline(string contentType) => contentType is "image/png" or "image/jpeg" or "image/webp" or "image/gif" or "video/webm" or "video/mp4" or "text/plain";
}
