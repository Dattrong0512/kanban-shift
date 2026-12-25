using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace FakeAgents;

/// <summary>
/// Files next to the fake executable control and record its behaviour (tests copy the fake into a private folder):
/// <c>fake-state.json</c> (login, sandbox), <c>fake-scenario.json</c> (scripted replies), <c>fake-log.jsonl</c> (invocations).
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

    /// <summary>Version, help, and model probes may write at once from separate processes. macOS would let them overwrite each other.</summary>
    private static void Append(string name, JsonObject entry)
    {
        var path = Path.Combine(Dir, name);
        lock (WriteLock)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var turn = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    File.AppendAllText(path, entry.ToJsonString() + "\n");
                    break;
                }
                catch (IOException) when (attempt < 50)
                {
                    Thread.Sleep(10);
                }
            }
        }
    }

    /// <summary>Appends a protocol trace entry (e.g. set_permission_mode or codex RPC params) to fake-events.jsonl.</summary>
    public static void LogEvent(string kind, JsonObject payload)
    {
        var entry = new JsonObject
        {
            ["event"] = kind,
            ["payload"] = payload,
        };
        Append("fake-events.jsonl", entry);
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

    /// <summary>The first scripted response whose "match" text occurs in the prompt.</summary>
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

        foreach (var r in responses.OfType<JsonObject>())
        {
            var match = r["match"]?.GetValue<string>() ?? "";
            if (prompt.Contains(match, StringComparison.Ordinal))
            {
                return r;
            }
        }

        return null;
    }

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
