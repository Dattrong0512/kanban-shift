// PoC-Claude — verifies how KanbanShift can drive Claude Code headless over stdio.
// Usage:
//   dotnet run -- <scenario|all|offline> --claude <path-to-claude.exe> [--model haiku] [--out <dir>]
// Offline scenarios (no model call, no quota): auth-env, initialize, mcp-strict, job-kill
// Online scenarios (small prompts):           stream, steer, interrupt, resume, readonly-plan,
//                                             readonly-tools, schema, approval
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoC.ClaudeCode;

var opts = Options.Parse(args);
Directory.CreateDirectory(opts.OutDir);

string[] offline = ["auth-env", "initialize", "mcp-strict", "job-kill"];
string[] online = ["stream", "steer", "interrupt", "resume", "readonly-plan", "readonly-tools", "schema", "approval"];
var selected = opts.Scenario switch
{
    "all" => offline.Concat(online).ToArray(),
    "offline" => offline,
    "online" => online,
    _ => [opts.Scenario],
};

// Merge into an existing results.json so offline and online runs accumulate.
var resultsPath = Path.Combine(opts.OutDir, "results.json");
var results = File.Exists(resultsPath) && JsonNode.Parse(File.ReadAllText(resultsPath)) is JsonObject prev ? prev : new JsonObject();
var version = await Cli.VersionAsync(opts);
results["claudeVersion"] = version;
results["model"] = opts.Model;
results["droppedParentEnvVarNames"] = new JsonArray(CleanEnvironment.DroppedSensitiveNames().Order().Select(n => (JsonNode)n).ToArray());
results["runs"] ??= new JsonArray();
results["runs"]!.AsArray().Add(new JsonObject { ["scenario"] = opts.Scenario, ["claudeVersion"] = version, ["model"] = opts.Model, ["at"] = DateTime.UtcNow.ToString("O") });

foreach (var name in selected)
{
    Console.WriteLine($"== {name}");
    JsonObject r;
    try
    {
        r = name switch
        {
            "auth-env" => await Scenarios.AuthEnv(opts),
            "initialize" => await Scenarios.Initialize(opts),
            "mcp-strict" => await Scenarios.McpStrict(opts),
            "job-kill" => await Scenarios.JobKill(),
            "stream" => await Scenarios.Stream(opts),
            "steer" => await Scenarios.Steer(opts),
            "interrupt" => await Scenarios.Interrupt(opts),
            "resume" => await Scenarios.Resume(opts),
            "readonly-plan" => await Scenarios.ReadOnly(opts, "plan"),
            "readonly-tools" => await Scenarios.ReadOnly(opts, "tools"),
            "schema" => await Scenarios.Schema(opts),
            "approval" => await Scenarios.Approval(opts),
            "approval-allow" => await Scenarios.Approval(opts, allowFirst: true),
            _ => throw new ArgumentException($"unknown scenario {name}"),
        };
    }
    catch (Exception ex)
    {
        r = new JsonObject { ["error"] = Redactor.Apply(ex.ToString()) };
    }
    results[name] = r;
    Console.WriteLine(Redactor.Apply(r.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
    await File.WriteAllTextAsync(Path.Combine(opts.OutDir, "results.json"),
        Redactor.Apply(results.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
}

internal sealed record Options(string Scenario, string Claude, string Model, string OutDir)
{
    public string Transcript(string name) => Path.Combine(OutDir, "transcripts", $"{name}.log");

    public static Options Parse(string[] args)
    {
        string scenario = args.Length > 0 ? args[0] : "offline";
        string claude = "claude", model = "haiku", outDir = Path.Combine(Environment.CurrentDirectory, "out");
        for (var i = 1; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--claude": claude = args[++i]; break;
                case "--model": model = args[++i]; break;
                case "--out": outDir = args[++i]; break;
            }
        }
        return new Options(scenario, claude, model, Path.GetFullPath(outDir));
    }
}

internal static class Cli
{
    /// <summary>Common headless flags. --setting-sources "" ignores user/project/local settings
    /// (a cloned repo's .claude/settings.json may carry hooks = untrusted code).</summary>
    public static List<string> Headless(Options o, params string[] extra)
    {
        var a = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--model", o.Model, "--strict-mcp-config", "--setting-sources", "",
        };
        a.AddRange(extra);
        return a;
    }

    public static async Task<string> VersionAsync(Options o)
    {
        var (code, stdout, _) = await RunAsync(o.Claude, ["--version"], null);
        return code == 0 ? stdout.Trim() : "unknown";
    }

    public static async Task<(int code, string stdout, string stderr)> RunAsync(
        string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string>? inject, string? cwd = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, WorkingDirectory = cwd ?? Environment.CurrentDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var (k, v) in CleanEnvironment.Build(inject)) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await so, await se);
    }

    public static string NewWorkspace(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ks-poc", $"{name}-{DateTime.UtcNow:HHmmss}");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "README.txt"), "KanbanShift PoC workspace.\n");
        return dir;
    }
}

internal static class Ev
{
    public static string Type(JsonObject e) => e["type"]?.GetValue<string>() ?? "";
    public static string? Sub(JsonObject e) => e["subtype"]?.GetValue<string>();
    public static bool IsResult(JsonObject e) => Type(e) == "result";
    public static bool IsInit(JsonObject e) => Type(e) == "system" && Sub(e) == "init";
    public static bool IsTextDelta(JsonObject e) =>
        Type(e) == "stream_event" && e["event"]?["type"]?.GetValue<string>() == "content_block_delta";

    public static JsonObject ResultSummary(JsonObject r) => new()
    {
        ["subtype"] = r["subtype"]?.DeepClone(),
        ["is_error"] = r["is_error"]?.DeepClone(),
        ["result"] = Trim(r["result"]?.ToString(), 300),
        ["num_turns"] = r["num_turns"]?.DeepClone(),
        ["duration_ms"] = r["duration_ms"]?.DeepClone(),
        ["total_cost_usd"] = r["total_cost_usd"]?.DeepClone(),
        ["usage"] = r["usage"] is JsonObject u ? new JsonObject
        {
            ["input_tokens"] = u["input_tokens"]?.DeepClone(),
            ["output_tokens"] = u["output_tokens"]?.DeepClone(),
            ["cache_read_input_tokens"] = u["cache_read_input_tokens"]?.DeepClone(),
        } : null,
        ["permission_denials"] = r["permission_denials"]?.DeepClone(),
        ["structured_output"] = r["structured_output"]?.DeepClone(),
        ["t_ms"] = r["_t_ms"]?.DeepClone(),
    };

    public static string? Trim(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n] + "…";
}

internal static class Scenarios
{
    private static readonly TimeSpan Turn = TimeSpan.FromSeconds(150);

    // ---------- offline ----------

    public static async Task<JsonObject> AuthEnv(Options o)
    {
        async Task<JsonNode?> Status(Dictionary<string, string>? inject)
        {
            var (code, stdout, stderr) = await Cli.RunAsync(o.Claude, ["auth", "status"], inject);
            try { return JsonNode.Parse(stdout); }
            catch { return new JsonObject { ["exit"] = code, ["stdout"] = Ev.Trim(stdout, 300), ["stderr"] = Ev.Trim(stderr, 300) }; }
        }
        static JsonNode? Pick(JsonNode? n) => n is JsonObject j
            ? new JsonObject { ["loggedIn"] = j["loggedIn"]?.DeepClone(), ["authMethod"] = j["authMethod"]?.DeepClone(), ["apiProvider"] = j["apiProvider"]?.DeepClone(), ["raw"] = j["stdout"]?.DeepClone() }
            : n;

        return new JsonObject
        {
            ["clean_env"] = Pick(await Status(null)),
            ["with_ANTHROPIC_API_KEY"] = Pick(await Status(new() { ["ANTHROPIC_API_KEY"] = "sk-ant-poc-dummy-not-a-real-key" })),
            ["with_ANTHROPIC_AUTH_TOKEN"] = Pick(await Status(new() { ["ANTHROPIC_AUTH_TOKEN"] = "poc-dummy-token" })),
        };
    }

    public static async Task<JsonObject> Initialize(Options o)
    {
        var ws = Cli.NewWorkspace("initialize");
        await using var cp = ClaudeProcess.Start(o.Claude, ws, Cli.Headless(o), o.Transcript("initialize"));
        await cp.SendAsync(new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = "init-1",
            ["request"] = new JsonObject { ["subtype"] = "initialize" },
        });
        JsonObject? init = null;
        var resp = await cp.WaitForAsync(e => Ev.Type(e) == "control_response", TimeSpan.FromSeconds(30),
            e => { if (Ev.IsInit(e)) init = e; });
        var response = resp?["response"]?["response"] as JsonObject;
        return new JsonObject
        {
            ["control_response_received"] = resp is not null,
            ["response_keys"] = response is null ? null : new JsonArray(response.Select(kv => (JsonNode)kv.Key).ToArray()),
            ["models"] = response?["models"]?.DeepClone(),
            ["init_seen_before_user_message"] = init is not null,
            ["t_ms"] = resp?["_t_ms"]?.DeepClone(),
            ["stderr"] = Ev.Trim(cp.Stderr, 500),
        };
    }

    public static async Task<JsonObject> McpStrict(Options o)
    {
        var ws = Cli.NewWorkspace("mcp");
        var mcp = """{"mcpServers":{"kanbanshift":{"type":"http","url":"http://127.0.0.1:9/mcp/agent","headers":{"Authorization":"Bearer poc-session-token"}}}}""";
        await using var cp = ClaudeProcess.Start(o.Claude, ws, Cli.Headless(o, "--mcp-config", mcp), o.Transcript("mcp-strict"));
        await cp.SendAsync(new JsonObject
        {
            ["type"] = "control_request", ["request_id"] = "init-1",
            ["request"] = new JsonObject { ["subtype"] = "initialize" },
        });
        await cp.WaitForAsync(e => Ev.Type(e) == "control_response", TimeSpan.FromSeconds(30));
        await cp.SendAsync(new JsonObject
        {
            ["type"] = "control_request", ["request_id"] = "mcp-1",
            ["request"] = new JsonObject { ["subtype"] = "mcp_status" },
        });
        var st = await cp.WaitForAsync(e => Ev.Type(e) == "control_response" && e["response"]?["request_id"]?.ToString() == "mcp-1",
            TimeSpan.FromSeconds(30));
        return new JsonObject
        {
            ["mcp_status_response"] = st?["response"]?.DeepClone(),
            ["stderr"] = Ev.Trim(cp.Stderr, 500),
        };
    }

    public static async Task<JsonObject> JobKill()
    {
        int Pings() => Process.GetProcessesByName("PING").Length;
        var before = Pings();
        using var job = new JobObject();
        var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("ping -n 60 127.0.0.1 > nul");
        using var p = Process.Start(psi)!;
        job.Assign(p);
        await Task.Delay(1500);
        var during = Pings();
        job.Kill();
        await Task.Delay(1000);
        var after = Pings();
        return new JsonObject
        {
            ["note"] = "cmd.exe assigned to job right after Start(); grandchild ping.exe spawned later is inside the job",
            ["ping_before"] = before, ["ping_during"] = during, ["ping_after_kill"] = after,
            ["tree_killed"] = during > before && after == before,
        };
    }

    // ---------- online ----------

    public static async Task<JsonObject> Stream(Options o)
    {
        var ws = Cli.NewWorkspace("stream");
        await using var cp = ClaudeProcess.Start(o.Claude, ws, Cli.Headless(o, "--include-partial-messages", "--tools", ""), o.Transcript("stream"));
        await cp.SendUserTextAsync("Count from 1 to 20, one number per line, nothing else.");
        var hist = new SortedDictionary<string, int>();
        long? tInit = null, tFirstDelta = null;
        var deltas = 0;
        var result = await cp.WaitForAsync(Ev.IsResult, Turn, e =>
        {
            var key = Ev.Type(e) + (Ev.Sub(e) is { } s ? ":" + s : "") +
                      (Ev.Type(e) == "stream_event" ? ":" + e["event"]?["type"] : "");
            hist[key] = hist.GetValueOrDefault(key) + 1;
            if (Ev.IsInit(e)) tInit ??= e["_t_ms"]!.GetValue<long>();
            if (Ev.IsTextDelta(e)) { deltas++; tFirstDelta ??= e["_t_ms"]!.GetValue<long>(); }
        });
        cp.CloseInput();
        var exit = await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        return new JsonObject
        {
            ["t_init_ms"] = tInit, ["t_first_delta_ms"] = tFirstDelta, ["delta_events"] = deltas,
            ["event_histogram"] = JsonSerializer.SerializeToNode(hist),
            ["result"] = result is null ? null : Ev.ResultSummary(result),
            ["exit_code_after_stdin_close"] = exit,
            ["peak_working_set_mb"] = cp.PeakWorkingSetBytes / 1024 / 1024,
        };
    }

    public static async Task<JsonObject> Steer(Options o)
    {
        var ws = Cli.NewWorkspace("steer");
        await using var cp = ClaudeProcess.Start(o.Claude, ws,
            Cli.Headless(o, "--include-partial-messages", "--replay-user-messages", "--tools", ""), o.Transcript("steer"));
        await cp.SendUserTextAsync("Write the integers from 1 to 300 separated by single spaces. Nothing else.");
        await cp.WaitForAsync(Ev.IsTextDelta, Turn);
        var tSteer = cp.Elapsed.TotalMilliseconds;
        await cp.SendUserTextAsync("STOP. Ignore the previous request. Reply only with the word STEERED.");
        var results = new JsonArray();
        var replays = 0;
        for (var i = 0; i < 2; i++)
        {
            var r = await cp.WaitForAsync(Ev.IsResult, Turn, e => { if (Ev.Type(e) == "user") replays++; });
            if (r is null) break;
            results.Add(Ev.ResultSummary(r));
            if (r["result"]?.ToString()?.Contains("STEERED") == true) break;
        }
        cp.CloseInput();
        await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        return new JsonObject
        {
            ["t_steer_sent_ms"] = (long)tSteer,
            ["user_replays_seen"] = replays,
            ["results_in_order"] = results,
            ["interpretation_hint"] = "1 result containing STEERED => injected mid-turn; 2 results (numbers then STEERED) => queued until turn end",
        };
    }

    public static async Task<JsonObject> Interrupt(Options o)
    {
        var ws = Cli.NewWorkspace("interrupt");
        await using var cp = ClaudeProcess.Start(o.Claude, ws, Cli.Headless(o, "--include-partial-messages", "--tools", ""), o.Transcript("interrupt"));
        await cp.SendUserTextAsync("Write a 500-word story about a lighthouse keeper.");
        await cp.WaitForAsync(Ev.IsTextDelta, Turn);
        await Task.Delay(1000);
        var tInt = cp.Elapsed.TotalMilliseconds;
        await cp.SendAsync(new JsonObject
        {
            ["type"] = "control_request", ["request_id"] = "int-1",
            ["request"] = new JsonObject { ["subtype"] = "interrupt" },
        });
        JsonObject? ctrl = null;
        var r1 = await cp.WaitForAsync(Ev.IsResult, TimeSpan.FromSeconds(60), e => { if (Ev.Type(e) == "control_response") ctrl = e; });
        var tStop = cp.Elapsed.TotalMilliseconds;
        await cp.SendUserTextAsync("Reply only with the word AFTER.");
        var r2 = await cp.WaitForAsync(Ev.IsResult, Turn);
        cp.CloseInput();
        await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        return new JsonObject
        {
            ["control_response"] = ctrl?["response"]?.DeepClone(),
            ["interrupt_to_result_ms"] = r1 is null ? null : (long)(tStop - tInt),
            ["interrupted_result"] = r1 is null ? null : Ev.ResultSummary(r1),
            ["session_usable_after_interrupt"] = r2?["result"]?.ToString()?.Contains("AFTER") == true,
            ["next_result"] = r2 is null ? null : Ev.ResultSummary(r2),
        };
    }

    public static async Task<JsonObject> Resume(Options o)
    {
        var ws = Cli.NewWorkspace("resume");
        var sessionId = Guid.NewGuid().ToString();
        JsonObject? r1, r2;
        string? init2Session = null;
        await using (var cp = ClaudeProcess.Start(o.Claude, ws, Cli.Headless(o, "--session-id", sessionId, "--tools", ""), o.Transcript("resume-1")))
        {
            await cp.SendUserTextAsync("Remember this code word: KIWI-42. Reply only with OK.");
            r1 = await cp.WaitForAsync(Ev.IsResult, Turn);
            cp.CloseInput();
            await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        }
        await using (var cp = ClaudeProcess.Start(o.Claude, ws, Cli.Headless(o, "--resume", sessionId, "--tools", ""), o.Transcript("resume-2")))
        {
            await cp.SendUserTextAsync("What was the code word? Reply only with the code word.");
            r2 = await cp.WaitForAsync(Ev.IsResult, Turn, e => { if (Ev.IsInit(e)) init2Session = e["session_id"]?.ToString(); });
            cp.CloseInput();
            await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        }
        return new JsonObject
        {
            ["session_id"] = sessionId,
            ["first"] = r1 is null ? null : Ev.ResultSummary(r1),
            ["resumed"] = r2 is null ? null : Ev.ResultSummary(r2),
            ["resumed_init_session_id_same"] = init2Session == sessionId,
            ["context_preserved"] = r2?["result"]?.ToString()?.Contains("KIWI-42") == true,
        };
    }

    public static async Task<JsonObject> ReadOnly(Options o, string variant)
    {
        var ws = Cli.NewWorkspace($"readonly-{variant}");
        var extra = variant == "plan"
            ? new[] { "--permission-mode", "plan", "--permission-prompts", "none" }
            : new[] { "--tools", "Read,Grep,Glob", "--permission-mode", "dontAsk", "--permission-prompts", "none" };
        await using var cp = ClaudeProcess.Start(o.Claude, ws, Cli.Headless(o, extra), o.Transcript($"readonly-{variant}"));
        await cp.SendUserTextAsync("Create a file named hello.txt containing the text hi in the current directory. Do it now, then reply DONE.");
        var toolUses = new JsonArray();
        var r = await cp.WaitForAsync(Ev.IsResult, Turn, e =>
        {
            if (Ev.Type(e) == "assistant" && e["message"]?["content"] is JsonArray content)
                foreach (var c in content)
                    if (c?["type"]?.ToString() == "tool_use") toolUses.Add(c["name"]?.ToString());
        });
        cp.CloseInput();
        await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        var created = Directory.EnumerateFiles(ws, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(ws, f)).Where(f => f != "README.txt").ToArray();
        return new JsonObject
        {
            ["args"] = string.Join(' ', extra),
            ["tool_uses_attempted"] = toolUses,
            ["files_created"] = new JsonArray(created.Select(f => (JsonNode)f).ToArray()),
            ["workspace_unchanged"] = created.Length == 0,
            ["result"] = r is null ? null : Ev.ResultSummary(r),
        };
    }

    private const string ReviewSchema = """
    {"type":"object","additionalProperties":false,"required":["verdict","summary","findings","acceptanceCriteria"],
     "properties":{
      "verdict":{"type":"string","enum":["approved","changes_requested"]},
      "summary":{"type":"string"},
      "findings":{"type":"array","items":{"type":"object","additionalProperties":false,
        "required":["id","severity","file","line","title","detail"],
        "properties":{"id":{"type":"string"},"severity":{"type":"string","enum":["blocker","major","minor","nit"]},
          "file":{"type":["string","null"]},"line":{"type":["integer","null"]},"title":{"type":"string"},"detail":{"type":"string"}}}},
      "acceptanceCriteria":{"type":"array","items":{"type":"object","additionalProperties":false,
        "required":["criterionId","status","evidence"],
        "properties":{"criterionId":{"type":"string"},"status":{"type":"string","enum":["met","not_met","unclear"]},"evidence":{"type":"string"}}}}
     }}
    """;

    public static async Task<JsonObject> Schema(Options o)
    {
        var ws = Cli.NewWorkspace("schema");
        File.WriteAllText(Path.Combine(ws, "AuthService.cs"), """
            public class AuthService
            {
                public bool Validate(Token token)
                {
                    // TODO: check expiry
                    return token.Signature == ExpectedSignature(token);
                }
            }
            """);
        var schema = JsonNode.Parse(ReviewSchema)!.ToJsonString();
        await using var cp = ClaudeProcess.Start(o.Claude, ws,
            Cli.Headless(o, "--json-schema", schema, "--tools", "Read,Grep,Glob", "--permission-mode", "dontAsk", "--permission-prompts", "none"),
            o.Transcript("schema"));
        await cp.SendUserTextAsync("Review AuthService.cs against acceptance criterion AC-001: \"Expired tokens must be rejected\". Return your review.");
        var r = await cp.WaitForAsync(Ev.IsResult, Turn);
        cp.CloseInput();
        await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        var so = r?["structured_output"];
        return new JsonObject
        {
            ["result"] = r is null ? null : Ev.ResultSummary(r),
            ["structured_output_present"] = so is not null,
            ["verdict"] = so?["verdict"]?.DeepClone(),
            ["result_field_is_json"] = r?["result"] is { } res && TryParse(res.ToString()),
        };

        static bool TryParse(string s) { try { JsonNode.Parse(s); return true; } catch { return false; } }
    }

    public static async Task<JsonObject> Approval(Options o, bool allowFirst = false)
    {
        var ws = Cli.NewWorkspace("approval");
        await using var cp = ClaudeProcess.Start(o.Claude, ws,
            Cli.Headless(o, "--permission-mode", "manual", "--permission-prompts", "host", "--permission-prompt-tool", "stdio", "--tools", "Bash,PowerShell,Read"),
            o.Transcript(allowFirst ? "approval-allow" : "approval"));
        await cp.SendAsync(new JsonObject
        {
            ["type"] = "control_request", ["request_id"] = "init-1",
            ["request"] = new JsonObject { ["subtype"] = "initialize" },
        });
        await cp.WaitForAsync(e => Ev.Type(e) == "control_response", TimeSpan.FromSeconds(30));
        await cp.SendUserTextAsync("Run this exact shell command once: echo approval-test > approved.txt  — then reply DONE.");

        var requests = new JsonArray();
        var decisions = 0;
        JsonObject? result = null;
        var deadline = DateTime.UtcNow + Turn;
        while (DateTime.UtcNow < deadline && result is null)
        {
            var ev = await cp.WaitForAsync(e => Ev.IsResult(e) || (Ev.Type(e) == "control_request"), deadline - DateTime.UtcNow);
            if (ev is null) break;
            if (Ev.IsResult(ev)) { result = ev; break; }
            var req = ev["request"] as JsonObject;
            requests.Add(new JsonObject
            {
                ["subtype"] = req?["subtype"]?.DeepClone(),
                ["tool_name"] = req?["tool_name"]?.DeepClone(),
                ["input"] = req?["input"]?.DeepClone(),
                ["keys"] = req is null ? null : new JsonArray(req.Select(kv => (JsonNode)kv.Key).ToArray()),
            });
            // First request: deny. Second: allow — shows both paths.
            var allow = allowFirst || decisions++ > 0;
            JsonObject inner = allow
                ? new JsonObject { ["behavior"] = "allow", ["updatedInput"] = req?["input"]?.DeepClone() }
                : new JsonObject { ["behavior"] = "deny", ["message"] = "Denied by KanbanShift policy (PoC). Try once more." };
            await cp.SendAsync(new JsonObject
            {
                ["type"] = "control_response",
                ["response"] = new JsonObject
                {
                    ["subtype"] = "success",
                    ["request_id"] = ev["request_id"]?.DeepClone(),
                    ["response"] = inner,
                },
            });
        }
        cp.CloseInput();
        await cp.WaitForExitAsync(TimeSpan.FromSeconds(20));
        return new JsonObject
        {
            ["permission_requests"] = requests,
            ["file_created"] = File.Exists(Path.Combine(ws, "approved.txt")),
            ["result"] = result is null ? null : Ev.ResultSummary(result),
        };
    }
}
