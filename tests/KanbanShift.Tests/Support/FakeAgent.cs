using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Tests;

/// <summary>A private copy of the fake claude.exe / codex.exe / gemini.exe with its own state, scenario and invocation log.</summary>
public sealed class FakeAgent : IDisposable
{
    private FakeAgent(ProviderKind kind, string dir)
    {
        Kind = kind;
        Dir = dir;
    }

    public ProviderKind Kind { get; }
    public string Dir { get; }
    public string Exe => Path.Combine(Dir, TestOs.Exe(Kind switch
    {
        ProviderKind.ClaudeCode => "claude",
        ProviderKind.Codex => "codex",
        ProviderKind.GeminiCli => "gemini",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind), Kind, null),
    }));

    public static FakeAgent Create(ProviderKind kind, object? state = null)
    {
        var name = kind switch
        {
            ProviderKind.ClaudeCode => "Claude",
            ProviderKind.Codex => "Codex",
            ProviderKind.GeminiCli => "Gemini",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        var config = AppContext.BaseDirectory.Split(Path.DirectorySeparatorChar).Contains("Release", StringComparer.OrdinalIgnoreCase) ? "Release" : "Debug";
        var source = Path.Combine(RepoRoot(), "tests", "FakeAgents", name, "bin", config, OperatingSystem.IsWindows() ? "net11.0-windows" : "net11.0");
        if (!Directory.Exists(source))
        {
            throw new InvalidOperationException($"Fake agent not built: {source}");
        }

        var dir = Path.Combine(Path.GetTempPath(), "ks-fake-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
        }

        var agent = new FakeAgent(kind, dir);
        if (state is not null)
        {
            agent.SetState(state);
        }

        return agent;
    }

    /// <summary>The same program under the name of Antigravity CLI, which it then acts as.</summary>
    public string AsAntigravity()
    {
        var path = Path.Combine(Dir, TestOs.Exe("agy"));
        File.Copy(Exe, path, overwrite: true);
        return path;
    }

    /// <summary>The same program as GitHub CLI. Returns its folder, for PATH.</summary>
    public string AsGitHubCli()
    {
        File.Move(Exe, Path.Combine(Dir, TestOs.Exe("gh")));
        return Dir;
    }

    public void SetState(object state) => File.WriteAllText(Path.Combine(Dir, "fake-state.json"), JsonSerializer.Serialize(state));

    /// <summary>Scripts the replies. Each response can be used again as often as its "times" allows, and nothing is released yet.</summary>
    public void SetScenario(object scenario)
    {
        foreach (var file in Directory.GetFiles(Dir, "fake-used-*").Concat(Directory.GetFiles(Dir, "fake-release-*")))
        {
            File.Delete(file);
        }

        File.WriteAllText(Path.Combine(Dir, "fake-scenario.json"), JsonSerializer.Serialize(scenario));
    }

    /// <summary>Lets every turn go on that waits for this name ("waitFor"), now and later.</summary>
    public void Release(string name) => File.WriteAllText(Path.Combine(Dir, "fake-release-" + name), "");

    /// <summary>What the fake reported about its protocol, such as each session/prompt.</summary>
    public IReadOnlyList<JsonObject> Events() => ReadLines("fake-events.jsonl");

    /// <summary>The folders in which the turns with this scripted "name" ran, oldest first.</summary>
    public IReadOnlyList<string> Scripted(string name) =>
        [.. Events().Where(e => e["event"]?.GetValue<string>() == "scripted" && e["payload"]!["name"]!.GetValue<string>() == name)
            .Select(e => e["payload"]!["cwd"]!.GetValue<string>())];

    /// <summary>Every invocation: args, environment variable NAMES, CODEX_HOME and cwd.</summary>
    public IReadOnlyList<JsonObject> Log() => ReadLines("fake-log.jsonl");

    private List<JsonObject> ReadLines(string file)
    {
        var path = Path.Combine(Dir, file);
        if (!File.Exists(path))
        {
            return [];
        }

        // A fake CLI may be writing right now: do not lock it out, and leave a half-written last line for the next read.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        return [.. text[..(text.LastIndexOf('\n') + 1)].Split('\n').Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())];
    }

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "kanban-shift.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    public void Dispose()
    {
        // Executables can remain mapped briefly after the Job Object has closed.
        for (var attempt = 0; Directory.Exists(Dir); attempt++)
        {
            try
            {
                Directory.Delete(Dir, true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 8)
                {
                    return;
                }

                Thread.Sleep(25 * (attempt + 1));
            }
        }
    }
}
