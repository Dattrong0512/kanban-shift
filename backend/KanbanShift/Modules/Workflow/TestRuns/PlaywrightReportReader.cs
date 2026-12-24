using System.Text;
using System.Text.Json;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>Reads the JSON report of Playwright Test (1.3x to 1.66 checked). Unknown or missing fields are skipped, never guessed.</summary>
internal static class PlaywrightReportReader
{
    private const int MaxSuiteDepth = 60;
    private const int MaxSteps = 50;
    private const int MaxLog = 64_000;
    private static readonly string[] LogStreams = ["stdout", "stderr"];
    private static readonly JsonElement Empty = JsonElement.Parse("[]");

    public static List<ParsedTest> Read(Stream report)
    {
        try
        {
            using var doc = JsonDocument.Parse(report, new JsonDocumentOptions { MaxDepth = 256 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("suites", out var suites) || suites.ValueKind != JsonValueKind.Array)
            {
                throw new TestReportException("The Playwright report has no tests in it.");
            }

            var rootDir = root.TryGetProperty("config", out var config) ? Text(config, "rootDir") : null;
            var tests = new List<ParsedTest>();
            foreach (var suite in suites.EnumerateArray())
            {
                // The outermost suite is the file.
                ReadSuite(suite, [], rootDir, tests, 0);
            }

            return tests;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new TestReportException("The Playwright report is broken, so single tests are not shown.", ex);
        }
    }

    private static void ReadSuite(JsonElement suite, string[] path, string? rootDir, List<ParsedTest> tests, int depth)
    {
        if (suite.ValueKind != JsonValueKind.Object || depth > MaxSuiteDepth)
        {
            return;
        }

        foreach (var spec in Items(suite, "specs"))
        {
            var title = Text(spec, "title") ?? "";
            var file = Text(spec, "file");
            foreach (var test in Items(spec, "tests"))
            {
                tests.Add(ReadTest(spec, test, title, path, rootDir is null || file is null ? file : Path.Combine(rootDir, file)));
            }
        }

        foreach (var child in Items(suite, "suites"))
        {
            ReadSuite(child, [.. path, Text(child, "title") ?? ""], rootDir, tests, depth + 1);
        }
    }

    private static ParsedTest ReadTest(JsonElement spec, JsonElement test, string title, string[] path, string? file)
    {
        var results = Items(test, "results").Where(r => r.ValueKind == JsonValueKind.Object).ToList();
        var status = Text(test, "status") switch
        {
            "expected" => ParsedTest.Passed,
            "flaky" => ParsedTest.Flaky,
            "skipped" => ParsedTest.Skipped,
            _ => ParsedTest.Failed,
        };

        // A flaky test shows why its first attempt failed, a failed test why the last one did.
        var withError = results.Where(r => r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object).ToList();
        var shown = status is ParsedTest.Failed or ParsedTest.Flaky && withError.Count > 0 ? withError[^1] : default;
        var message = "";
        var line = Number(spec, "line");
        if (shown.ValueKind == JsonValueKind.Object)
        {
            var error = shown.GetProperty("error");
            message = AssertionText.Clean(Text(error, "message") ?? Text(error, "value"));
            if (error.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.Object && file is not null
                && SamePath(Text(location, "file"), file))
            {
                line = Number(location, "line") ?? line;
            }

            var snippet = AssertionText.Clean(Text(error, "snippet"));
            if (snippet.Length > 0)
            {
                message += "\n\n" + snippet;
            }
        }
        else if (status == ParsedTest.Failed)
        {
            message = results.Count > 0 ? $"The test ended with the status \"{Text(results[^1], "status")}\"." : "The test did not run.";
        }

        var (expected, actual) = AssertionText.Read(message);
        var final = results.Count > 0 ? results[^1] : default;
        return new ParsedTest(title, status)
        {
            Suite = path.Length == 0 ? null : string.Join(" › ", path),
            File = file,
            IsFileKnown = true,
            Line = line,
            Project = Text(test, "projectName"),
            DurationMs = results.Sum(Duration),
            Retries = Math.Max(0, results.Count - 1),
            Expected = expected,
            Actual = actual,
            Error = message.Length == 0 ? null : message,
            Log = status is ParsedTest.Failed or ParsedTest.Flaky ? Log(final) : null,
            Steps = final.ValueKind == JsonValueKind.Object ? [.. ReadSteps(final).Take(MaxSteps)] : [],
            Tags = [.. Items(spec, "tags").Where(t => t.ValueKind == JsonValueKind.String).Select(t => "@" + t.GetString()!.TrimStart('@'))],
            Attachments = [.. results.SelectMany((r, attempt) => Items(r, "attachments").Select(a => ReadAttachment(a, attempt))).OfType<ParsedAttachment>()],
        };
    }

    private static double Duration(JsonElement result) =>
        result.TryGetProperty("duration", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var ms) && ms > 0 ? ms : 0;

    private static IEnumerable<string> ReadSteps(JsonElement result) =>
        Items(result, "steps").Select(s => (Text(s, "title") ?? "")
            + (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? " (failed)" : ""));

    private static ParsedAttachment? ReadAttachment(JsonElement attachment, int attempt)
    {
        var name = Text(attachment, "name") ?? "attachment";
        if (Text(attachment, "path") is { Length: > 0 } path)
        {
            return new ParsedAttachment(name, path, null, attempt);
        }

        return attachment.ValueKind == JsonValueKind.Object && attachment.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String && body.TryGetBytesFromBase64(out var bytes)
            ? new ParsedAttachment(name + Extension(Text(attachment, "contentType")), null, bytes, attempt)
            : null;
    }

    /// <summary>Inline content has no file name. Only types that are shown as they are get one.</summary>
    private static string Extension(string? contentType) => contentType switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        "application/json" or "text/plain" or "text/markdown" => ".txt",
        _ => ".bin",
    };

    private static string? Log(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var b = new StringBuilder();
        foreach (var stream in LogStreams)
        {
            foreach (var entry in Items(result, stream))
            {
                b.Append(Text(entry, "text"));
                if (b.Length > MaxLog)
                {
                    return b.ToString(0, MaxLog);
                }
            }
        }

        return b.Length == 0 ? null : b.ToString();
    }

    private static bool SamePath(string? a, string b)
    {
        try
        {
            return a is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static JsonElement.ArrayEnumerator Items(JsonElement parent, string name) =>
        (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list
            : Empty).EnumerateArray();

    private static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Number(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0
            ? number
            : null;
}
