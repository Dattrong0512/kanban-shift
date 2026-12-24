using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>
/// Everything a QA agent can do (D36). The agent has no shell: each tool maps to one fixed command of the Playwright CLI, the host checks
/// every argument, and text goes after "--" so it can never become an option. There is no tool for scripts, uploads, cookies, storage,
/// request mocking, attaching to another browser or installing anything.
/// </summary>
internal sealed partial class QaTools(QaRunRegistry runs, QaStore store, QaEvidence evidence, SecretRedactor redactor, BrowserQaOptions options) : IAgentStepTools
{
    public const string BrowserQaStep = "browserQa";
    private const int MaxText = 2000;
    private const int MaxSnapshot = 16_000;
    private const string Ref = """{"type":"string","description":"The element's ref from the latest snapshot, such as e12."}""";
    private const string RefOnly = """{"ref":""" + Ref + "}";
    private static readonly string[] Severities = ["critical", "high", "medium", "low"];
    private static readonly string[] CriterionResults = ["passed", "failed", "notTested"];

    [GeneratedRegex("^[a-z0-9]{1,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex RefPattern();

    [GeneratedRegex(@"^[A-Za-z0-9]{1,20}(\+[A-Za-z0-9]{1,20}){0,3}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    private sealed class InvalidArgumentException(string message) : Exception(message);

    public string StepName => BrowserQaStep;

    public IReadOnlyList<AgentStepTool> Tools { get; } =
    [
        new("qa_switch", "Go to another window. Each window is one application with one account. Its page stays as you left it.",
            Schema("""{"window":{"type":"string","description":"Id of the window, such as W2."}}""", "window")),
        new("qa_open", "Open a page of the app under test by its path.", Schema("""{"path":{"type":"string","description":"Path that starts with /, such as /orders?open=1."}}""", "path")),
        new("qa_back", "Go back one page.", Schema("{}")),
        new("qa_snapshot", "Read the current page as text with element refs.", Schema("{}")),
        new("qa_click", "Click an element.", Schema(RefOnly, "ref")),
        new("qa_hover", "Move the mouse over an element.", Schema(RefOnly, "ref")),
        new("qa_fill", "Replace the text of a field.", Schema($$"""{"ref":{{Ref}}, "text":{"type":"string"} }""", "ref", "text")),
        new("qa_fill_password", "Type the password of this window's account into a password field. You never see it.", Schema(RefOnly, "ref")),
        new("qa_select", "Choose an option of a dropdown.", Schema($$"""{"ref":{{Ref}}, "value":{"type":"string"} }""", "ref", "value")),
        new("qa_check", "Turn a checkbox or radio button on or off.", Schema($$"""{"ref":{{Ref}}, "on":{"type":"boolean"} }""", "ref", "on")),
        new("qa_press", "Press a key or a key combination.", Schema("""{"key":{"type":"string","description":"Such as Enter, Tab, ArrowDown or Control+A."}}""", "key")),
        new("qa_dialog", "Accept or dismiss the dialog that the page opened.", Schema("""{"accept":{"type":"boolean"}}""", "accept")),
        new("qa_resize", "Change the window size.", Schema("""{"width":{"type":"integer","minimum":240,"maximum":2560},"height":{"type":"integer","minimum":240,"maximum":1600}}""", "width", "height")),
        new("qa_screenshot", "Save a picture of the page as evidence. Returns its name.", Schema("""{"label":{"type":"string","description":"What the picture shows, in a few words."}}""", "label")),
        new("qa_console", "Read warnings and errors of the page.", Schema("{}")),
        new("qa_requests", "List the network requests of the page.", Schema("{}")),
        new("qa_report_bug", "Report one bug that you reproduced.", Schema(
            """
            {"title":{"type":"string"},"severity":{"type":"string","enum":["critical","high","medium","low"]},
             "criterion":{"type":"string","description":"Id of the acceptance criterion it breaks. Leave it out when there is none."},
             "window":{"type":"string","description":"Id of the window that shows the bug. Leave it out for the current window."},
             "steps":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":20},
             "expected":{"type":"string"},"actual":{"type":"string"},
             "screenshot":{"type":"string","description":"Name returned by qa_screenshot."}}
            """, "title", "severity", "steps", "expected", "actual")),
        new("qa_finish", "End the test with a result for every acceptance criterion. Call it once, at the very end.", Schema(
            """
            {"summary":{"type":"string","description":"What you tested and what you found, in at most five sentences."},
             "criteria":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","result"],
               "properties":{"id":{"type":"string"},"result":{"type":"string","enum":["passed","failed","notTested"]},"note":{"type":"string"}}}}}
            """, "summary", "criteria")),
    ];

    public async Task<AgentStepToolResult> CallAsync(string sessionId, string tool, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct = default)
    {
        if (runs.OfSession(sessionId) is not { Current: not null } run || run.Finished.Task.IsCompleted)
        {
            return Fail("This test run has ended.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Stop.Token);
        try
        {
            await run.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail("This test run has ended.");
        }

        try
        {
            if (run.Finished.Task.IsCompleted)
            {
                return Fail("This test run has ended.");
            }

            return tool switch
            {
                "qa_report_bug" => await ReportBugAsync(run, arguments).ConfigureAwait(false),
                "qa_finish" => await FinishAsync(run, arguments, linked.Token).ConfigureAwait(false),
                _ => await BrowseAsync(run, tool, arguments, linked.Token).ConfigureAwait(false),
            };
        }
        catch (Exception ex) when (ex is InvalidArgumentException or BrowserQaException)
        {
            return Fail(redactor.Redact(ex.Message));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail("This test run has ended.");
        }
        finally
        {
            run.Gate.Release();
        }
    }

    private async Task<AgentStepToolResult> BrowseAsync(ActiveQaRun run, string tool, IReadOnlyDictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (run.Actions >= options.MaxActions)
        {
            return Fail("You reached the limit of browser actions. Report what you found and call qa_finish.");
        }

        if (tool == "qa_switch")
        {
            await run.SwitchAsync(WindowOf(run, args), ct).ConfigureAwait(false);
        }

        var window = run.Current!;
        var browser = window.Browser!;
        if (tool == "qa_screenshot")
        {
            return await ScreenshotAsync(run, browser, Text(args, "label", 200), ct).ConfigureAwait(false);
        }

        string[]? command = tool switch
        {
            "qa_open" => ["goto", PageOf(browser.App, args)],
            "qa_back" => ["go-back"],
            "qa_click" => ["click", RefOf(args)],
            "qa_hover" => ["hover", RefOf(args)],
            "qa_fill" => ["fill", RefOf(args), "--", Text(args, "text", MaxText, allowEmpty: true)],
            "qa_fill_password" => ["fill", RefOf(args), "--", window.Password is null
                ? throw new InvalidArgumentException("This window has no password. Use qa_fill, or test without signing in.")
                : window.PasswordName],
            "qa_select" => ["select", RefOf(args), "--", Text(args, "value", 500)],
            "qa_check" => [Flag(args, "on") ? "check" : "uncheck", RefOf(args)],
            "qa_press" => ["press", KeyOf(args)],
            "qa_dialog" => [Flag(args, "accept") ? "dialog-accept" : "dialog-dismiss"],
            "qa_resize" => ["resize", Size(args, "width", 2560), Size(args, "height", 1600)],
            "qa_console" => ["--raw", "console", "warning"],
            "qa_requests" => ["--raw", "requests"],
            "qa_snapshot" or "qa_switch" => null,
            _ => throw new InvalidArgumentException("Unknown tool."),
        };
        run.Actions++;
        await store.SaveActionsAsync(run).ConfigureAwait(false);
        if (command is not null)
        {
            var result = await browser.RunAsync(command, ct).ConfigureAwait(false);
            if (!result.Ok || command[0] == "--raw")
            {
                return new AgentStepToolResult(result.Output.Length == 0 ? "Nothing to show." : Limit(result.Output), !result.Ok);
            }
        }

        var snapshot = await browser.RunAsync(["--raw", "snapshot"], ct).ConfigureAwait(false);
        return new AgentStepToolResult(Limit(snapshot.Output), !snapshot.Ok);
    }

    private async Task<AgentStepToolResult> ScreenshotAsync(ActiveQaRun run, PlaywrightBrowser browser, string label, CancellationToken ct)
    {
        if (run.Screenshots >= options.MaxScreenshots)
        {
            return Fail("You reached the limit of screenshots.");
        }

        run.Actions++;
        run.Screenshots++;
        var name = $"screenshot-{run.Screenshots:00}.png";
        var taken = await browser.RunAsync(["screenshot", "--filename=" + name], ct).ConfigureAwait(false);
        if (!taken.Ok)
        {
            return Fail(Limit(taken.Output));
        }

        if (!await evidence.SaveScreenshotAsync(run, browser.Folder, name, run.Windows.Count == 1 ? label : $"{run.Current!.Label}: {label}").ConfigureAwait(false))
        {
            return Fail("The browser did not save a usable picture.");
        }

        await store.SaveActionsAsync(run).ConfigureAwait(false);
        return new AgentStepToolResult(name);
    }

    private async Task<AgentStepToolResult> ReportBugAsync(ActiveQaRun run, IReadOnlyDictionary<string, JsonElement> args)
    {
        if (run.Bugs >= options.MaxBugs)
        {
            return Fail("You reached the limit of bug reports. Call qa_finish.");
        }

        var severity = Text(args, "severity", 20);
        if (!Severities.Contains(severity))
        {
            throw new InvalidArgumentException("severity must be one of: " + string.Join(", ", Severities) + ".");
        }

        if (!args.TryGetValue("steps", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidArgumentException("steps must be a list of texts.");
        }

        var steps = list.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => Clean(s.GetString()!, 500)).Where(s => s.Length > 0).Take(20).ToList();
        if (steps.Count == 0)
        {
            throw new InvalidArgumentException("Give at least one step.");
        }

        var number = await store.AddBugAsync(run, new NewQaBug(Text(args, "title", 200), severity, CriterionOf(run, Optional(args, "criterion", 40)), steps,
            Text(args, "expected", MaxText), Text(args, "actual", MaxText), Optional(args, "screenshot", 40),
            WindowOf(run, args).Label)).ConfigureAwait(false);
        if (number is null)
        {
            return Fail("There is no screenshot with this name. Use a name that qa_screenshot returned.");
        }

        run.Bugs++;
        return new AgentStepToolResult($"Bug {number} is saved.");
    }

    private async Task<AgentStepToolResult> FinishAsync(ActiveQaRun run, IReadOnlyDictionary<string, JsonElement> args, CancellationToken ct)
    {
        var summary = Text(args, "summary", MaxText);
        if (!args.TryGetValue("criteria", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidArgumentException("criteria must be a list.");
        }

        var reported = new Dictionary<string, (string Result, string? Note)>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
        {
            var fields = item.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            var key = CriterionOf(run, Text(fields, "id", 40))!;
            var result = Text(fields, "result", 20);
            if (!CriterionResults.Contains(result))
            {
                throw new InvalidArgumentException("result must be one of: " + string.Join(", ", CriterionResults) + ".");
            }

            reported[key] = (result, Optional(fields, "note", 500));
        }

        // A reported bug wins over "passed", and a criterion the agent left out was not tested.
        var broken = await store.BrokenCriteriaAsync(run.RunId, ct).ConfigureAwait(false);
        await store.SaveResultAsync(run, summary, [.. run.Criteria.Select(c =>
        {
            var (result, note) = reported.TryGetValue(c.Key, out var r) ? r : ("notTested", "The agent reported no result.");
            return new BrowserQaCriterionDto(c.Key, c.Text, broken.Contains(c.Key) ? "failed" : result, note);
        })]).ConfigureAwait(false);
        run.Finished.TrySetResult();
        return new AgentStepToolResult("The test is finished. Stop here.");
    }

    // ================================================================ arguments

    private static QaWindow WindowOf(ActiveQaRun run, IReadOnlyDictionary<string, JsonElement> args) =>
        Raw(args, "window") is not { } id
            ? run.Current!
            : run.Windows.FirstOrDefault(w => w.Id == id)
              ?? throw new InvalidArgumentException("Unknown window. Use one of: " + string.Join(", ", run.Windows.Select(w => w.Id)) + ".");

    private static string PageOf(Uri app, IReadOnlyDictionary<string, JsonElement> args) =>
        QaAddress.TryResolve(app, Raw(args, "path"), out var url)
            ? url.AbsoluteUri
            : throw new InvalidArgumentException("path must start with / and stay inside the app.");

    private static string RefOf(IReadOnlyDictionary<string, JsonElement> args) =>
        Raw(args, "ref") is { } value && RefPattern().IsMatch(value)
            ? value
            : throw new InvalidArgumentException("ref must be an element ref from the latest snapshot, such as e12.");

    private static string KeyOf(IReadOnlyDictionary<string, JsonElement> args) =>
        Raw(args, "key") is { } value && KeyPattern().IsMatch(value)
            ? value
            : throw new InvalidArgumentException("key must be a key name such as Enter or Control+A.");

    private static bool Flag(IReadOnlyDictionary<string, JsonElement> args, string name) =>
        args.TryGetValue(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw new InvalidArgumentException($"{name} must be true or false.");

    private static string Size(IReadOnlyDictionary<string, JsonElement> args, string name, int max) =>
        args.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 240 && number <= max
            ? number.ToString(CultureInfo.InvariantCulture)
            : throw new InvalidArgumentException($"{name} must be a whole number from 240 to {max}.");

    private static string? CriterionOf(ActiveQaRun run, string? key) =>
        key is null || run.Criteria.Any(c => c.Key == key)
            ? key
            : throw new InvalidArgumentException(run.Criteria.Count == 0
                ? "This ticket has no acceptance criteria."
                : "Unknown criterion. Use one of: " + string.Join(", ", run.Criteria.Select(c => c.Key)) + ".");

    /// <summary>Text to type is passed on unchanged; everything that is stored goes through <see cref="Clean"/>.</summary>
    private string Text(IReadOnlyDictionary<string, JsonElement> args, string name, int max, bool allowEmpty = false)
    {
        var value = Raw(args, name) ?? throw new InvalidArgumentException($"{name} is missing.");
        if (value.Contains('\0', StringComparison.Ordinal) || value.Length > max)
        {
            throw new InvalidArgumentException($"{name} must be text of at most {max} characters.");
        }

        if (allowEmpty)
        {
            return value;
        }

        var clean = Clean(value, max);
        return clean.Length > 0 ? clean : throw new InvalidArgumentException($"{name} is empty.");
    }

    private string? Optional(IReadOnlyDictionary<string, JsonElement> args, string name, int max) =>
        Raw(args, name) is { } value && Clean(value, max) is { Length: > 0 } clean ? clean : null;

    private string Clean(string value, int max)
    {
        var clean = redactor.Redact(value).Trim();
        return clean.Length > max ? clean[..max] : clean;
    }

    private static string? Raw(IReadOnlyDictionary<string, JsonElement> args, string name) =>
        args.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Limit(string text) => text.Length > MaxSnapshot ? text[..MaxSnapshot] + "\n[shortened]" : text;

    private static AgentStepToolResult Fail(string message) => new(message, IsError: true);

    private static string Schema(string properties, params string[] required) =>
        $$"""{"type":"object","properties":{{properties}},"required":{{JsonSerializer.Serialize(required)}},"additionalProperties":false}""";
}
