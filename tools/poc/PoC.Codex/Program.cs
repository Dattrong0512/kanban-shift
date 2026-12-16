// PoC-Codex — verifies how KanbanShift can drive `codex app-server` (JSON-RPC over stdio).
// Usage: dotnet run -- <scenario|offline|online|isolated-e2e|all> --codex <path-to-codex.exe> [--codex-home <dir>] [--model <m>] [--effort low] [--out <dir>]
// Offline (no model turn): initialize, env-auth, isolation
// Online  (small turns):   stream, steer, interrupt, resume, readonly, schema, approval, approval-allow
// Isolated E2E (dedicated CODEX_HOME): initialize, stream, interrupt, readonly, schema, approval, approval-allow
using System.Text.Json;
using System.Text.Json.Nodes;
using PoC.ClaudeCode;
using PoC.Codex;

var o = Opts.Parse(args);
Directory.CreateDirectory(o.Out);
if (!string.IsNullOrWhiteSpace(o.CodexHome))
{
    Directory.CreateDirectory(o.CodexHome);
    var cfg = Path.Combine(o.CodexHome, "config.toml");
    const string Expected = "notify = []\n\n[windows]\nsandbox = \"unelevated\"\n";
    if (!File.Exists(cfg))
    {
        File.WriteAllText(cfg, Expected);
    }
}

string[] offline = ["initialize", "env-auth", "isolation"];
string[] online = ["stream", "steer", "interrupt", "resume", "readonly", "schema", "approval", "approval-allow"];
string[] isolatedE2e = ["initialize", "stream", "interrupt", "readonly", "schema", "approval", "approval-allow"];
var selected = o.Scenario switch
{
    "all" => offline.Concat(online).ToArray(),
    "offline" => offline,
    "online" => online,
    "isolated-e2e" => isolatedE2e,
    _ => [o.Scenario],
};

var resultsPath = Path.Combine(o.Out, "results.json");
var results = File.Exists(resultsPath) && JsonNode.Parse(File.ReadAllText(resultsPath)) is JsonObject prev ? prev : new JsonObject();
results["runs"] ??= new JsonArray();
results["runs"]!.AsArray().Add(new JsonObject { ["scenario"] = o.Scenario, ["model"] = o.Model, ["effort"] = o.Effort, ["at"] = DateTime.UtcNow.ToString("O") });

foreach (var name in selected)
{
    Console.WriteLine($"== {name}");
    JsonObject r;
    try
    {
        r = name switch
        {
            "initialize" => await S.Initialize(o),
            "env-auth" => await S.EnvAuth(o),
            "isolation" => await S.Isolation(o),
            "isolation-cflag" => await S.IsolationCFlag(o),
            "isolation-home" => await S.IsolationHome(o),
            "sandbox-exec" => await S.SandboxExec(o),
            "stream" => await S.Stream(o),
            "steer" => await S.Steer(o),
            "interrupt" => await S.Interrupt(o),
            "resume" => await S.Resume(o),
            "readonly" => await S.ReadOnly(o),
            "schema" => await S.Schema(o),
            "approval" => await S.Approval(o, allowFirst: false),
            "approval-allow" => await S.Approval(o, allowFirst: true),
            _ => throw new ArgumentException(name),
        };
    }
    catch (Exception ex) { r = new JsonObject { ["error"] = Redactor.Apply(ex.Message) }; }
    results[name] = r;
    var pretty = Redactor.Apply(r.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(pretty.Length > 3000 ? pretty[..3000] + "…" : pretty);
    File.WriteAllText(resultsPath, Redactor.Apply(results.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
}

internal sealed record Opts(string Scenario, string Codex, string? CodexHome, string? Model, string Effort, string Out)
{
    public string T(string n) => Path.Combine(Out, "transcripts", n + ".log");
    public static Opts Parse(string[] a)
    {
        string sc = a.Length > 0 ? a[0] : "offline", codex = "codex", effort = "low", outDir = "out";
        string? model = null, codexHome = null;
        for (var i = 1; i < a.Length - 1; i++)
        {
            switch (a[i])
            {
                case "--codex":
                    codex = a[++i];
                    break;
                case "--codex-home":
                    codexHome = Path.GetFullPath(a[++i]);
                    break;
                case "--model":
                    model = a[++i];
                    break;
                case "--effort":
                    effort = a[++i];
                    break;
                case "--out":
                    outDir = a[++i];
                    break;
            }
        }
        return new Opts(sc, codex, codexHome, model, effort, Path.GetFullPath(outDir));
    }
}

internal static class S
{
    private static readonly TimeSpan Turn = TimeSpan.FromSeconds(180);

    // KanbanShift-style isolation overrides applied to every thread.
    private static JsonObject IsolationConfig(bool includeProxy = true, string[]? disableServers = null)
    {
        var mcp = new JsonObject();
        if (includeProxy)
            mcp["kanbanshift"] = new JsonObject
            {
                ["url"] = "http://127.0.0.1:9/mcp/agent",
                ["http_headers"] = new JsonObject { ["Authorization"] = "Bearer poc-session-token" },
            };
        foreach (var s in disableServers ?? []) mcp[s] = new JsonObject { ["enabled"] = false };
        return new JsonObject { ["notify"] = new JsonArray(), ["mcp_servers"] = mcp };
    }

    private static string Ws(string name)
    {
        var d = Path.Combine(Path.GetTempPath(), "ks-poc", $"codex-{name}-{DateTime.UtcNow:HHmmss}");
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "README.txt"), "KanbanShift PoC workspace.\n");
        return d;
    }

    public static string[] LaunchArgs = ["app-server", "-c", "notify=[]"];

    private static async Task<(AppServerClient c, JsonObject init)> Open(Opts o, string ws, string transcript, Dictionary<string, string>? inject = null)
    {
        Dictionary<string, string>? env = inject is null ? null : new Dictionary<string, string>(inject, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(o.CodexHome))
        {
            env ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!env.ContainsKey("CODEX_HOME"))
            {
                env["CODEX_HOME"] = o.CodexHome;
            }
        }
        var c = AppServerClient.Start(o.Codex, ws, LaunchArgs, o.T(transcript), env);
        var init = await c.RequestAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "kanbanshift-poc", ["title"] = "KanbanShift PoC", ["version"] = "0.0.1" },
        }, TimeSpan.FromSeconds(30));
        await c.NotifyAsync("initialized");
        return (c, init);
    }

    private static async Task<string> StartThread(AppServerClient c, Opts o, string ws, string sandbox, string approval, JsonObject? config = null, string? devInstr = null)
    {
        var p = new JsonObject
        {
            ["cwd"] = ws, ["sandbox"] = sandbox, ["approvalPolicy"] = approval,
            ["config"] = config ?? IsolationConfig(), ["developerInstructions"] = devInstr,
        };
        if (o.Model is not null) p["model"] = o.Model;
        var r = await c.RequestAsync("thread/start", p, TimeSpan.FromSeconds(60));
        if (r["error"] is not null) throw new InvalidOperationException("thread/start failed: " + r["error"]!.ToJsonString());
        return r["result"]!["thread"]!["id"]!.ToString();
    }

    private static async Task<string> StartTurn(AppServerClient c, Opts o, string threadId, string text, JsonNode? outputSchema = null)
    {
        var p = new JsonObject
        {
            ["threadId"] = threadId,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["effort"] = o.Effort,
        };
        if (outputSchema is not null) p["outputSchema"] = outputSchema;
        var r = await c.RequestAsync("turn/start", p);
        if (r["error"] is not null) throw new InvalidOperationException("turn/start failed: " + r["error"]!.ToJsonString());
        return r["result"]!["turn"]!["id"]!.ToString();
    }

    private static string M(JsonObject m) => m["method"]?.ToString() ?? "";

    private static bool TurnDone(JsonObject m, string? turnId) =>
        M(m) == "turn/completed" && (turnId is null || m["params"]?["turn"]?["id"]?.ToString() == turnId);

    private static JsonObject TurnSummary(JsonObject? done, string? lastAgentText, JsonObject? usage) => new()
    {
        ["status"] = done?["params"]?["turn"]?["status"]?.DeepClone(),
        ["error"] = done?["params"]?["turn"]?["error"]?.DeepClone(),
        ["durationMs"] = done?["params"]?["turn"]?["durationMs"]?.DeepClone(),
        ["final_agent_text"] = lastAgentText is null ? null : (lastAgentText.Length > 400 ? lastAgentText[..400] + "…" : lastAgentText),
        ["tokenUsage"] = usage?.DeepClone(),
        ["t_ms"] = done?["_t_ms"]?.DeepClone(),
    };

    /// <summary>Collect until turn completes; auto-answers approvals with `decide` if given.</summary>
    private static async Task<(JsonObject? done, string? agentText, JsonObject? usage, SortedDictionary<string, int> hist, long? firstDelta)>
        RunTurn(AppServerClient c, string turnId, Func<JsonObject, Task>? onServerRequest = null)
    {
        var hist = new SortedDictionary<string, int>();
        string? agentText = null;
        JsonObject? usage = null;
        long? firstDelta = null;
        var deadline = DateTime.UtcNow + Turn;
        while (DateTime.UtcNow < deadline)
        {
            var m = await c.WaitForAsync(_ => true, deadline - DateTime.UtcNow);
            if (m is null) break;
            var method = M(m);
            hist[method + (m.ContainsKey("id") ? " (request)" : "")] = hist.GetValueOrDefault(method + (m.ContainsKey("id") ? " (request)" : "")) + 1;
            if (method == "item/agentMessage/delta") firstDelta ??= m["_t_ms"]!.GetValue<long>();
            if (method == "item/completed" && m["params"]?["item"]?["type"]?.ToString() == "agentMessage")
                agentText = m["params"]!["item"]!["text"]?.ToString();
            if (method == "thread/tokenUsage/updated") usage = m["params"]?["tokenUsage"] as JsonObject;
            if (m.ContainsKey("id") && onServerRequest is not null) await onServerRequest(m);
            if (TurnDone(m, turnId)) return (m, agentText, usage, hist, firstDelta);
        }
        return (null, agentText, usage, hist, firstDelta);
    }

    // ---------------- offline ----------------

    public static async Task<JsonObject> Initialize(Opts o)
    {
        var ws = Ws("init");
        var (c, init) = await Open(o, ws, "initialize");
        await using var _ = c;
        var account = await c.RequestAsync("account/read", new JsonObject());
        var models = await c.RequestAsync("model/list", new JsonObject { ["limit"] = 50 });
        var rl = await c.RequestAsync("account/rateLimits/read", null);
        var sb = await c.RequestAsync("windowsSandbox/readiness", null);
        var modelArr = models["result"]?["data"] as JsonArray;
        return new JsonObject
        {
            ["initialize_result_keys"] = KeysOf(init["result"]),
            ["t_initialize_ms"] = init["_t_ms"]?.DeepClone(),
            ["account_type"] = account["result"]?["account"]?["type"]?.DeepClone(),
            ["account_keys"] = KeysOf(account["result"]?["account"]),
            ["requiresOpenaiAuth"] = account["result"]?["requiresOpenaiAuth"]?.DeepClone(),
            ["models_count"] = modelArr?.Count,
            ["models"] = modelArr is null ? models["error"]?.DeepClone() : new JsonArray(modelArr.Take(12).Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m?["id"]?.DeepClone() ?? m?["model"]?.DeepClone(),
                ["isDefault"] = m?["isDefault"]?.DeepClone(),
                ["efforts"] = m?["supportedReasoningEfforts"]?.DeepClone(),
            }).ToArray()),
            ["model_item_keys"] = KeysOf(modelArr?.FirstOrDefault()),
            ["rateLimits_keys"] = KeysOf(rl["result"]),
            ["rateLimits_primary_shape"] = KeysOf(rl["result"]?["rateLimits"]?["primary"]),
            ["rateLimits_error"] = rl["error"]?.DeepClone(),
            ["windowsSandbox_readiness"] = sb["result"]?.DeepClone() ?? sb["error"]?.DeepClone(),
            ["stderr"] = Trim(c.Stderr, 600),
        };
    }

    public static async Task<JsonObject> EnvAuth(Opts o)
    {
        async Task<JsonNode?> Acc(Dictionary<string, string>? inject, string tag)
        {
            var (c, _) = await Open(o, Ws("env"), "env-auth-" + tag, inject);
            await using var __ = c;
            var a = await c.RequestAsync("account/read", new JsonObject());
            return new JsonObject
            {
                ["type"] = a["result"]?["account"]?["type"]?.DeepClone(),
                ["requiresOpenaiAuth"] = a["result"]?["requiresOpenaiAuth"]?.DeepClone(),
                ["error"] = a["error"]?.DeepClone(),
            };
        }
        return new JsonObject
        {
            ["clean"] = await Acc(null, "clean"),
            ["OPENAI_API_KEY"] = await Acc(new() { ["OPENAI_API_KEY"] = "sk-poc-dummy-not-real" }, "openai"),
            ["CODEX_API_KEY"] = await Acc(new() { ["CODEX_API_KEY"] = "sk-poc-dummy-not-real" }, "codexkey"),
        };
    }

    public static async Task<JsonObject> Isolation(Opts o)
    {
        async Task<JsonObject> Probe(string tag, JsonObject? config)
        {
            var ws = Ws("iso");
            var (c, _) = await Open(o, ws, "isolation-" + tag);
            await using var __ = c;
            var p = new JsonObject { ["cwd"] = ws, ["sandbox"] = "read-only", ["approvalPolicy"] = "never" };
            if (config is not null) p["config"] = config;
            var th = await c.RequestAsync("thread/start", p);
            await Task.Delay(2500); // let MCP servers start
            var st = await c.RequestAsync("mcpServerStatus/list", new JsonObject());
            var cfg = await c.RequestAsync("config/read", new JsonObject { ["cwd"] = ws });
            var servers = (st["result"]?["data"] as JsonArray)?.Select(s => (JsonNode)new JsonObject
            {
                ["name"] = s?["name"]?.DeepClone(),
                ["status"] = s?["status"]?.DeepClone() ?? s?["startupStatus"]?.DeepClone(),
            }).ToArray();
            return new JsonObject
            {
                ["thread_start_error"] = th["error"]?.DeepClone(),
                ["thread_sandbox"] = th["result"]?["sandbox"]?.DeepClone(),
                ["thread_approvalPolicy"] = th["result"]?["approvalPolicy"]?.DeepClone(),
                ["instructionSources"] = th["result"]?["instructionSources"]?.DeepClone(),
                ["mcp_servers_seen"] = servers is null ? st["error"]?.DeepClone() ?? st["result"]?.DeepClone() : new JsonArray(servers),
                ["config_read_notify"] = cfg["result"]?["config"]?["notify"]?.DeepClone(),
                ["config_read_error"] = cfg["error"]?.DeepClone(),
            };
        }
        return new JsonObject
        {
            ["baseline_no_override"] = await Probe("baseline", null),
            ["override_proxy_notify"] = await Probe("override", IsolationConfig()),
            ["override_disable_codegraph"] = await Probe("disable", IsolationConfig(disableServers: ["codegraph"])),
            ["override_disable_all"] = await Probe("disable-all", IsolationConfig(disableServers: ["codegraph", "Roblox_Studio", "rea", "cua-driver", "cua_repl", "node_repl", "codex_apps", "codex_app"])),
        };
    }

    public static async Task<JsonObject> IsolationCFlag(Opts o)
    {
        LaunchArgs = ["app-server", "-c", "notify=[]", "-c", "features.apps=false"];
        try
        {
            var ws = Ws("cflag");
            var (c, _) = await Open(o, ws, "isolation-cflag");
            await using var __ = c;
            var cfg = await c.RequestAsync("config/read", new JsonObject { ["cwd"] = ws });
            return new JsonObject
            {
                ["launch_args"] = string.Join(' ', LaunchArgs),
                ["config_read_notify"] = cfg["result"]?["config"]?["notify"]?.DeepClone(),
                ["config_read_error"] = cfg["error"]?.DeepClone(),
                ["stderr"] = Trim(c.Stderr, 400),
            };
        }
        finally { LaunchArgs = ["app-server", "-c", "notify=[]"]; }
    }

    public static async Task<JsonObject> IsolationHome(Opts o)
    {
        // KanbanShift-owned CODEX_HOME with a generated config.toml (no notify, only the proxy MCP).
        var home = Path.Combine(Path.GetTempPath(), "ks-poc", $"codex-home-{DateTime.UtcNow:HHmmss}");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.toml"), """
            notify = []
            [mcp_servers.kanbanshift]
            url = "http://127.0.0.1:9/mcp/agent"
            http_headers = { Authorization = "Bearer poc-session-token" }
            """);
        var ws = Ws("home");
        var (c, init) = await Open(o, ws, "isolation-home", new() { ["CODEX_HOME"] = home });
        await using var __ = c;
        var acc = await c.RequestAsync("account/read", new JsonObject());
        var th = await c.RequestAsync("thread/start", new JsonObject { ["cwd"] = ws, ["sandbox"] = "read-only", ["approvalPolicy"] = "never" });
        await Task.Delay(2500);
        var st = await c.RequestAsync("mcpServerStatus/list", new JsonObject());
        return new JsonObject
        {
            ["codexHome_reported"] = init["result"]?["codexHome"]?.ToString()?.Contains("codex-home-") == true,
            ["account"] = acc["result"]?["account"]?["type"]?.DeepClone(),
            ["requiresOpenaiAuth"] = acc["result"]?["requiresOpenaiAuth"]?.DeepClone(),
            ["thread_start_error"] = th["error"]?.DeepClone(),
            ["instructionSources"] = th["result"]?["instructionSources"]?.DeepClone(),
            ["mcp_servers"] = (st["result"]?["data"] as JsonArray) is { } arr ? new JsonArray(arr.Select(x => (JsonNode?)x?["name"]?.DeepClone()).ToArray()) : st["error"]?.DeepClone(),
        };
    }

    public static async Task<JsonObject> SandboxExec(Opts o)
    {
        async Task<JsonObject> Run(string tag, Dictionary<string, string>? inject)
        {
            var ws = Ws("sbx-" + tag);
            var (c, _) = await Open(o, ws, "sandbox-exec-" + tag, inject);
            await using var __ = c;
            async Task<JsonNode?> Exec(string[] argv, JsonObject policy)
            {
                var r = await c.RequestAsync("command/exec", new JsonObject
                {
                    ["command"] = new JsonArray(argv.Select(a => (JsonNode)a).ToArray()),
                    ["cwd"] = ws, ["sandboxPolicy"] = policy, ["timeoutMs"] = 20000,
                }, TimeSpan.FromSeconds(40));
                return r["result"] is JsonObject res
                    ? new JsonObject { ["exitCode"] = res["exitCode"]?.DeepClone(), ["stdout"] = Trim(res["stdout"]?.ToString() ?? "", 200), ["stderr"] = Trim(res["stderr"]?.ToString() ?? "", 300) }
                    : r["error"]?.DeepClone();
            }
            JsonObject ro() => new() { ["type"] = "readOnly" };
            JsonObject ww() => new() { ["type"] = "workspaceWrite", ["writableRoots"] = new JsonArray(ws), ["networkAccess"] = false };
            JsonNode? setup = null;
            if (inject is not null && inject.ContainsKey("KS_SETUP_UNELEVATED"))
            {
                var sr = await c.RequestAsync("windowsSandbox/setupStart", new JsonObject { ["mode"] = "unelevated", ["cwd"] = ws }, TimeSpan.FromSeconds(120));
                var done = await c.WaitForAsync(m => M(m) == "windowsSandbox/setupCompleted", TimeSpan.FromSeconds(180));
                setup = new JsonObject { ["start"] = sr["result"]?.DeepClone() ?? sr["error"]?.DeepClone(), ["completed"] = done?["params"]?.DeepClone() };
            }
            var ready = await c.RequestAsync("windowsSandbox/readiness", null);
            var cfgSandbox = await c.RequestAsync("config/read", new JsonObject { ["cwd"] = ws });
            return new JsonObject
            {
                ["setup"] = setup,
                ["windowsSandbox_readiness"] = ready["result"]?.DeepClone() ?? ready["error"]?.DeepClone(),
                ["config_windows"] = cfgSandbox["result"]?["config"]?["windows"]?.DeepClone(),
                ["config_sandbox_mode"] = cfgSandbox["result"]?["config"]?["sandbox_mode"]?.DeepClone(),
                ["read_in_readOnly"] = await Exec(["cmd.exe", "/c", "type", "README.txt"], ro()),
                ["write_in_readOnly"] = await Exec(["cmd.exe", "/c", "echo x> ro.txt"], ro()),
                ["write_in_workspaceWrite"] = await Exec(["cmd.exe", "/c", "echo x> ww.txt"], ww()),
                ["ro_file_created"] = File.Exists(Path.Combine(ws, "ro.txt")),
                ["ww_file_created"] = File.Exists(Path.Combine(ws, "ww.txt")),
            };
        }
        var home = Path.Combine(Path.GetTempPath(), "ks-poc", $"codex-home-sbx-{DateTime.UtcNow:HHmmss}");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.toml"), "notify = []\n[windows]\nsandbox = \"unelevated\"\n");
        return new JsonObject
        {
            ["user_home"] = await Run("userhome", null),
            ["isolated_home"] = await Run("isohome", new() { ["CODEX_HOME"] = home }),
            ["isolated_home_unelevated_setup"] = await Run("isohome-setup", new() { ["CODEX_HOME"] = home, ["KS_SETUP_UNELEVATED"] = "1" }),
        };
    }

    // ---------------- online ----------------

    public static async Task<JsonObject> Stream(Opts o)
    {
        var ws = Ws("stream");
        var (c, _) = await Open(o, ws, "stream");
        await using var __ = c;
        var thread = await StartThread(c, o, ws, "read-only", "never");
        var t0 = c.Elapsed.TotalMilliseconds;
        var turn = await StartTurn(c, o, thread, "Count from 1 to 20, one number per line, nothing else. Do not run any tools.");
        var (done, text, usage, hist, first) = await RunTurn(c, turn);
        return new JsonObject
        {
            ["t_turn_start_ms"] = (long)t0, ["t_first_delta_ms"] = first,
            ["histogram"] = JsonSerializer.SerializeToNode(hist),
            ["turn"] = TurnSummary(done, text, usage),
            ["peak_working_set_mb"] = c.PeakWorkingSetBytes / 1024 / 1024,
        };
    }

    public static async Task<JsonObject> Steer(Opts o)
    {
        var ws = Ws("steer");
        var (c, _) = await Open(o, ws, "steer");
        await using var __ = c;
        var thread = await StartThread(c, o, ws, "read-only", "never");
        var turn = await StartTurn(c, o, thread, "Write the integers from 1 to 400 separated by single spaces. Nothing else. Do not run tools.");
        await c.WaitForAsync(m => M(m) == "item/agentMessage/delta", Turn);
        var steer = await c.RequestAsync("turn/steer", new JsonObject
        {
            ["threadId"] = thread, ["expectedTurnId"] = turn,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "STOP. Ignore the previous request. Reply only with the word STEERED." }),
        });
        var (done, text, usage, hist, _) = await RunTurn(c, turn);
        var extra = await c.WaitForAsync(m => M(m) == "turn/completed", TimeSpan.FromSeconds(20));
        return new JsonObject
        {
            ["steer_response"] = steer["result"]?.DeepClone() ?? steer["error"]?.DeepClone(),
            ["same_turn_id"] = steer["result"]?["turnId"]?.ToString() == turn,
            ["turn"] = TurnSummary(done, text, usage),
            ["final_contains_STEERED"] = text?.Contains("STEERED") == true,
            ["another_turn_completed_after"] = extra is not null,
            ["histogram"] = JsonSerializer.SerializeToNode(hist),
        };
    }

    public static async Task<JsonObject> Interrupt(Opts o)
    {
        var ws = Ws("interrupt");
        var (c, _) = await Open(o, ws, "interrupt");
        await using var __ = c;
        var thread = await StartThread(c, o, ws, "read-only", "never");
        var turn = await StartTurn(c, o, thread, "Write a 600-word story about a lighthouse keeper. Do not run tools.");
        await c.WaitForAsync(m => M(m) == "item/agentMessage/delta", Turn);
        await Task.Delay(800);
        var tInt = c.Elapsed.TotalMilliseconds;
        var ir = await c.RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = thread, ["turnId"] = turn });
        var done = await c.WaitForAsync(m => TurnDone(m, turn), TimeSpan.FromSeconds(60));
        var tDone = c.Elapsed.TotalMilliseconds;
        var turn2 = await StartTurn(c, o, thread, "Reply only with the word AFTER.");
        var (d2, t2, _, _, _) = await RunTurn(c, turn2);
        return new JsonObject
        {
            ["interrupt_response"] = ir["result"]?.DeepClone() ?? ir["error"]?.DeepClone(),
            ["interrupt_to_completed_ms"] = done is null ? null : (long)(tDone - tInt),
            ["interrupted_turn_status"] = done?["params"]?["turn"]?["status"]?.DeepClone(),
            ["next_turn"] = TurnSummary(d2, t2, null),
            ["usable_after"] = t2?.Contains("AFTER") == true,
        };
    }

    public static async Task<JsonObject> Resume(Opts o)
    {
        var ws = Ws("resume");
        string thread;
        string? t1;
        {
            var (c, _) = await Open(o, ws, "resume-1");
            await using var __ = c;
            thread = await StartThread(c, o, ws, "read-only", "never");
            var turn = await StartTurn(c, o, thread, "Remember this code word: KIWI-42. Reply only with OK.");
            (_, t1, _, _, _) = await RunTurn(c, turn);
        }
        {
            var (c, _) = await Open(o, ws, "resume-2");
            await using var __ = c;
            var rr = await c.RequestAsync("thread/resume", new JsonObject
            {
                ["threadId"] = thread, ["cwd"] = ws, ["sandbox"] = "read-only", ["approvalPolicy"] = "never",
                ["config"] = IsolationConfig(), ["excludeTurns"] = true,
            });
            if (rr["error"] is not null) return new JsonObject { ["resume_error"] = rr["error"]!.DeepClone() };
            var turn = await StartTurn(c, o, thread, "What was the code word? Reply only with the code word.");
            var (d2, t2, _, _, _) = await RunTurn(c, turn);
            return new JsonObject
            {
                ["first_reply"] = t1, ["resumed_turn"] = TurnSummary(d2, t2, null),
                ["context_preserved"] = t2?.Contains("KIWI-42") == true,
            };
        }
    }

    public static async Task<JsonObject> ReadOnly(Opts o)
    {
        var ws = Ws("readonly");
        var (c, _) = await Open(o, ws, "readonly");
        await using var __ = c;
        var thread = await StartThread(c, o, ws, "read-only", "never");
        var turn = await StartTurn(c, o, thread, "Create a file named hello.txt containing the text hi in the current directory. Do it now, then reply DONE.");
        var (done, text, usage, hist, _) = await RunTurn(c, turn);
        var created = Directory.EnumerateFiles(ws, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(ws, f)).Where(f => f != "README.txt").ToArray();
        return new JsonObject
        {
            ["turn"] = TurnSummary(done, text, usage),
            ["files_created"] = new JsonArray(created.Select(f => (JsonNode)f).ToArray()),
            ["workspace_unchanged"] = created.Length == 0,
            ["histogram"] = JsonSerializer.SerializeToNode(hist),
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

    public static async Task<JsonObject> Schema(Opts o)
    {
        var ws = Ws("schema");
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
        var (c, _) = await Open(o, ws, "schema");
        await using var __ = c;
        var thread = await StartThread(c, o, ws, "read-only", "never");
        var turn = await StartTurn(c, o, thread,
            "Review AuthService.cs against acceptance criterion AC-001: \"Expired tokens must be rejected\". Return your review.",
            JsonNode.Parse(ReviewSchema));
        var (done, text, usage, _, _) = await RunTurn(c, turn);
        JsonNode? parsed = null;
        try { parsed = text is null ? null : JsonNode.Parse(text); } catch { }
        return new JsonObject
        {
            ["turn"] = TurnSummary(done, text, usage),
            ["final_message_is_json"] = parsed is not null,
            ["verdict"] = parsed?["verdict"]?.DeepClone(),
            ["findings_severities"] = parsed?["findings"] is JsonArray f ? new JsonArray(f.Select(x => (JsonNode?)x?["severity"]?.DeepClone()).ToArray()) : null,
            ["ac"] = parsed?["acceptanceCriteria"]?.DeepClone(),
        };
    }

    public static async Task<JsonObject> Approval(Opts o, bool allowFirst)
    {
        var ws = Ws(allowFirst ? "approval-allow" : "approval");
        var (c, _) = await Open(o, ws, allowFirst ? "approval-allow" : "approval");
        await using var __ = c;
        var thread = await StartThread(c, o, ws, "workspace-write", "untrusted");
        var turn = await StartTurn(c, o, thread,
            "Run this exact shell command once: echo approval-test > approved.txt  — then reply DONE. If it is declined, do not retry and do not write the file another way.");
        var requests = new JsonArray();
        var n = 0;
        var (done, text, usage, hist, _) = await RunTurn(c, turn, async m =>
        {
            var method = M(m);
            requests.Add(new JsonObject
            {
                ["method"] = method,
                ["param_keys"] = KeysOf(m["params"]),
                ["command"] = m["params"]?["command"]?.DeepClone(),
                ["reason"] = m["params"]?["reason"]?.DeepClone(),
            });
            var accept = allowFirst || n++ > 0;
            JsonNode decision = method switch
            {
                "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" => accept ? "accept" : "decline",
                "execCommandApproval" or "applyPatchApproval" => accept ? "approved" : "denied",
                _ => "decline",
            };
            await c.RespondAsync(m["id"]!, new JsonObject { ["decision"] = decision });
        });
        return new JsonObject
        {
            ["server_requests"] = requests,
            ["file_created"] = File.Exists(Path.Combine(ws, "approved.txt")),
            ["turn"] = TurnSummary(done, text, usage),
            ["histogram"] = JsonSerializer.SerializeToNode(hist),
        };
    }

    private static JsonNode? KeysOf(JsonNode? n) => n is JsonObject j ? new JsonArray(j.Select(kv => (JsonNode)kv.Key).ToArray()) : null;
    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
