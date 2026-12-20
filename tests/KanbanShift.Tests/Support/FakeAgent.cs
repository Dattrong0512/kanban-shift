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
    public string Exe => Path.Combine(Dir, Kind switch
    {
        ProviderKind.ClaudeCode => "claude.exe",
        ProviderKind.Codex => "codex.exe",
        ProviderKind.GeminiCli => "gemini.exe",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind), Kind, null),
    });

    public static FakeAgent Create(ProviderKind kind, object? state = null)
    {
        var name = kind switch
        {
            ProviderKind.ClaudeCode => "Claude",
            ProviderKind.Codex => "Codex",
            ProviderKind.GeminiCli => "Gemini",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        var config = AppContext.BaseDirectory.Contains(@"\Release\", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        var source = Path.Combine(RepoRoot(), "tests", "FakeAgents", name, "bin", config, "net11.0-windows");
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

    public void SetState(object state) => File.WriteAllText(Path.Combine(Dir, "fake-state.json"), JsonSerializer.Serialize(state));

    public void SetScenario(object scenario) => File.WriteAllText(Path.Combine(Dir, "fake-scenario.json"), JsonSerializer.Serialize(scenario));

    /// <summary>Every invocation: args, environment variable NAMES, CODEX_HOME and cwd.</summary>
    public IReadOnlyList<JsonObject> Log()
    {
        var path = Path.Combine(Dir, "fake-log.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        return [.. File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())];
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
