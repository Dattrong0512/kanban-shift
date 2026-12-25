using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace FakeAgents;

/// <summary>
/// Files next to the fake executable control and record its behaviour (tests copy the fake into a private folder):
/// <c>fake-state.json</c> (login, sandbox), <c>fake-scenario.json</c> (scripted replies), <c>fake-log.jsonl</c> (invocations),
/// <c>fake-events.jsonl</c> (protocol traces), <c>fake-used-*</c> and <c>fake-release-*</c> (see <see cref="Scenario"/>).
/// </summary>
internal static class FakeIo
{
    private static readonly Lock WriteLock = new();
    private static readonly Stream Stdout = Console.OpenStandardOutput();

    public static string Dir => AppContext.BaseDirectory;

    public static JsonObject State()
    {
        var path = Path.Combine(Dir, "fake-state.json");
        return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))!.AsObject() : [];
    }

    public static bool Flag(string name, bool fallback)
    {
        return State()[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
    }

    public static string? Setting(string name)
    {
        return State()[name]?.GetValue<string>();
    }

    /// <summary>Records argv and the names (never values) of the environment variables the fake received.</summary>
    public static void LogInvocation(string[] args)
    {
        var env = Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var geminiSettings = Environment.GetEnvironmentVariable("GEMINI_CLI_SYSTEM_SETTINGS_PATH");
        var entry = new JsonObject
        {
            ["args"] = new JsonArray([.. args.Select(a => (JsonNode)JsonValue.Create(a)!)]),
            ["env"] = new JsonArray([.. env.Select(e => (JsonNode)JsonValue.Create(e)!)]),
            ["autoCompactWindow"] = Environment.GetEnvironmentVariable("CLAUDE_CODE_AUTO_COMPACT_WINDOW"),
            ["codexHome"] = Environment.GetEnvironmentVariable("CODEX_HOME"),
            ["geminiHome"] = Environment.GetEnvironmentVariable("GEMINI_CLI_HOME"),
            ["geminiSettingsPath"] = geminiSettings,
            ["geminiPolicyPath"] = ArgValue(args, "--policy"),
            ["geminiMcpServers"] = ServerNamesFromFile(geminiSettings, "mcpServers"),
            ["cwd"] = Environment.CurrentDirectory,
            ["mcpServers"] = ServerNamesFromFile(ArgValue(args, "--mcp-config"), "mcpServers"),
        };
        Append("fake-log.jsonl", entry);
    }

    /// <summary>Appends a protocol trace entry (e.g. set_permission_mode or codex RPC params) to fake-events.jsonl.</summary>
    public static void LogEvent(string kind, JsonObject payload)
    {
        Append("fake-events.jsonl", new JsonObject
        {
            ["event"] = kind,
            ["payload"] = payload,
        });
    }

    /// <summary>Version, help and model probes and the parallel agents of a team write from separate processes, so a busy file is tried again.
    /// The lock file is for macOS, which would let them overwrite each other.</summary>
    private static void Append(string file, JsonObject entry)
    {
        var path = Path.Combine(Dir, file);
        lock (WriteLock)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var turn = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    File.AppendAllText(path, entry.ToJsonString() + "\n");
                    return;
                }
                catch (IOException) when (attempt < 200)
                {
                    Thread.Sleep(10);
                }
            }
        }
    }

    /// <summary>Server names (never headers) from a JSON config file; null when absent or not a readable file.</summary>
    private static JsonArray? ServerNamesFromFile(string? path, string property)
    {
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        var servers = JsonNode.Parse(File.ReadAllText(path))?[property] as JsonObject;
        return servers is null ? null : new JsonArray([.. servers.Select(s => (JsonNode)JsonValue.Create(s.Key)!)]);
    }

    public static bool Replay(JsonObject? scenario)
    {
        if (scenario?["events"] is not JsonArray events)
        {
            return false;
        }

        foreach (var message in events.OfType<JsonObject>())
        {
            Send(message);
        }

        return true;
    }

    public static void Send(JsonNode message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        lock (WriteLock)
        {
            Stdout.Write(bytes);
            Stdout.Flush();
        }
    }

    /// <summary>Reads stdin lines on a background thread so turns can be interrupted while streaming.</summary>
    public static ChannelReader<JsonObject> StartReader()
    {
        var channel = Channel.CreateUnbounded<JsonObject>();
        var thread = new Thread(() =>
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (line.Trim().Length == 0)
                {
                    continue;
                }

                if (JsonNode.Parse(line) is JsonObject obj)
                {
                    channel.Writer.TryWrite(obj);
                }
            }

            channel.Writer.TryComplete();
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return channel.Reader;
    }

    /// <summary>
    /// The first scripted response whose "match" text occurs in the prompt. Optional keys for agents that work in parallel:
    /// "times" (only that many turns get the response, counted over all processes of this fake), "waitFor" (the turn waits until the test releases
    /// that name), "fail" ("error", "rateLimited" or "auth"), "name" (reports the turn and its folder as a "scripted" event).
    /// </summary>
    public static JsonObject? Scenario(string prompt)
    {
        var path = Path.Combine(Dir, "fake-scenario.json");
        if (!File.Exists(path))
        {
            return null;
        }

        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        if (root["responses"] is not JsonArray responses)
        {
            return null;
        }

        foreach (var (index, r) in responses.OfType<JsonObject>().Index())
        {
            var match = r["match"]?.GetValue<string>() ?? "";
            if (!prompt.Contains(match, StringComparison.Ordinal) || (r["times"]?.GetValue<int>() is { } times && !Claim(index, times)))
            {
                continue;
            }

            if (r["name"]?.GetValue<string>() is { } name)
            {
                LogEvent("scripted", new JsonObject
                {
                    ["name"] = name,
                    ["cwd"] = Environment.CurrentDirectory,
                });
            }

            return r;
        }

        return null;
    }

    /// <summary>Takes one use of a response. Each use is a file that only one process can create.</summary>
    private static bool Claim(int index, int times)
    {
        for (var use = 1; use <= times; use++)
        {
            var path = Path.Combine(Dir, $"fake-used-{index}-{use}");
            try
            {
                File.Open(path, FileMode.CreateNew).Dispose();
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another turn has this use.
            }
        }

        return false;
    }

    /// <summary>True while the scripted turn has to wait: "delayMs" for that long, "waitFor" until the test releases the name.</summary>
    public static bool Holds(JsonObject? scenario, int waitedMs) =>
        (scenario?["delayMs"]?.GetValue<int>() ?? 0) > waitedMs
        || (scenario?["waitFor"]?.GetValue<string>() is { } name && !File.Exists(Path.Combine(Dir, "fake-release-" + name)));

    /// <summary>"error" fails after the files are written, the other two as soon as the turn starts.</summary>
    public static bool Fails(JsonObject? scenario, string how) => scenario?["fail"]?.GetValue<string>() == how;

    /// <summary>Applies a scenario "writeFiles" map relative to the working directory (simulates code edits).</summary>
    public static void WriteFiles(JsonObject? scenario)
    {
        if (scenario?["writeFiles"] is not JsonObject files)
        {
            return;
        }

        foreach (var (name, content) in files)
        {
            var full = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, name));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content?.GetValue<string>() ?? "");
        }
    }

    /// <summary>Text between "[name:" and "]" in the prompt, if present.</summary>
    public static string? Directive(string prompt, string name)
    {
        var start = prompt.IndexOf("[" + name + ":", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += name.Length + 2;
        var end = prompt.IndexOf(']', start);
        return end < 0 ? null : prompt[start..end];
    }

    public static IEnumerable<string> Chunks(string text, int size)
    {
        for (var i = 0; i < text.Length; i += size)
        {
            yield return text.Substring(i, Math.Min(size, text.Length - i));
        }
    }

    public static string? ArgValue(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
