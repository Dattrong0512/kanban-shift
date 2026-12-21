using System.Text.RegularExpressions;

namespace KanbanShift.Tests;

/// <summary>
/// D21 module boundaries, enforced on source text (fast, no extra dependency):
/// - Infrastructure never depends on Modules.
/// - A module may reference another module only through its public `Contracts` namespace (facade + events).
/// - Startup safety rules (D12/D31) that must never regress.
/// </summary>
public partial class ArchitectureTests
{
    private static readonly string Backend = FindBackend();

    private static string FindBackend()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "kanban-shift.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repo root not found"), "backend", "KanbanShift");
    }

    private static IEnumerable<(string File, string Text)> Sources(string sub) =>
        Directory.Exists(Path.Combine(Backend, sub))
            ? Directory.EnumerateFiles(Path.Combine(Backend, sub), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .Select(f => (f, File.ReadAllText(f)))
            : [];

    [Fact]
    public void Infrastructure_does_not_depend_on_modules()
    {
        var offenders = Sources("Infrastructure").Where(s => s.Text.Contains("KanbanShift.Modules", StringComparison.Ordinal)).Select(s => s.File).ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void Modules_reference_each_other_only_through_contracts()
    {
        var offenders = new List<string>();
        var modulesRoot = Path.Combine(Backend, "Modules");
        foreach (var (file, text) in Sources("Modules"))
        {
            var own = Path.GetRelativePath(modulesRoot, file).Split(Path.DirectorySeparatorChar)[0];
            foreach (Match m in ModuleRef().Matches(text))
            {
                var target = m.Groups[1].Value;
                var rest = m.Groups[2].Value;
                if (target != own && rest != ".Contracts" && !rest.StartsWith(".Contracts.", StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetRelativePath(Backend, file)} → Modules.{target}{rest}");
                }
            }
        }
        Assert.Empty(offenders);
    }

    [Fact]
    public void No_unsafe_hosting_patterns()
    {
        var all = Sources("").ToList();
        Assert.DoesNotContain(all, s => s.Text.Contains("0.0.0.0", StringComparison.Ordinal));
        Assert.DoesNotContain(all, s => s.Text.Contains("AllowAnyOrigin", StringComparison.Ordinal));
        Assert.DoesNotContain(all, s => s.Text.Contains("UseForwardedHeaders", StringComparison.Ordinal));
        Assert.DoesNotContain(all, s => s.Text.Contains("Assembly.Location", StringComparison.Ordinal));
    }

    [Fact]
    public void App_settings_table_is_owned_by_a_single_module()
    {
        var modulesRoot = Path.Combine(Backend, "Modules");
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (file, text) in Sources("Modules"))
        {
            var relative = Path.GetRelativePath(modulesRoot, file);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length >= 2 && string.Equals(parts[1], "Contracts", StringComparison.Ordinal))
            {
                continue;
            }

            if (AppSettingsSqlRef().IsMatch(text))
            {
                owners.Add(parts[0]);
            }
        }

        Assert.Equal(["Sessions"], owners.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Terminal_sessions_table_is_owned_by_a_single_module()
    {
        var modulesRoot = Path.Combine(Backend, "Modules");
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (file, text) in Sources("Modules"))
        {
            var relative = Path.GetRelativePath(modulesRoot, file);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length >= 2 && string.Equals(parts[1], "Contracts", StringComparison.Ordinal))
            {
                continue;
            }

            if (TerminalSessionsSqlRef().IsMatch(text))
            {
                owners.Add(parts[0]);
            }
        }

        Assert.Equal(["Terminals"], owners.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Usage_turns_table_is_owned_by_a_single_module()
    {
        var modulesRoot = Path.Combine(Backend, "Modules");
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (file, text) in Sources("Modules"))
        {
            var relative = Path.GetRelativePath(modulesRoot, file);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length >= 2 && string.Equals(parts[1], "Contracts", StringComparison.Ordinal))
            {
                continue;
            }

            if (UsageTurnsSqlRef().IsMatch(text))
            {
                owners.Add(parts[0]);
            }
        }

        Assert.Equal(["Usage"], owners.Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@"\bKanbanShift\.Modules\.([A-Za-z_][A-Za-z0-9_]*)((?:\.[A-Za-z_][A-Za-z0-9_]*)*)")]
    private static partial Regex ModuleRef();

    [GeneratedRegex(@"\b(?:FROM|INTO|UPDATE|DELETE\s+FROM|JOIN)\s+app_settings\b", RegexOptions.IgnoreCase)]
    private static partial Regex AppSettingsSqlRef();

    [GeneratedRegex(@"\b(?:FROM|INTO|UPDATE|DELETE\s+FROM|JOIN)\s+terminal_sessions\b", RegexOptions.IgnoreCase)]
    private static partial Regex TerminalSessionsSqlRef();

    [GeneratedRegex(@"\b(?:FROM|INTO|UPDATE|DELETE\s+FROM|JOIN)\s+(?:usage_turns|usage_log_checkpoints)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UsageTurnsSqlRef();
}
