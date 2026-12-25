using System.Text;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.SlashCommands;

/// <summary>
/// Scans project and user custom command and skill files with strict count, size, symlink-boundary,
/// and credential-exclusion guardrails. Reads only name, description and argument hint from front matter.
/// </summary>
internal static class SlashCommandFileScanner
{
    internal const int MaxFilesPerScan = 100;
    internal const long MaxFileBytes = 32 * 1024;
    internal const int MaxHeaderChars = 4096;
    internal const int MaxDirectoryDepth = 5;
    private const int MaxDescriptionLength = 160;
    private const int MaxHintLength = 60;

    private static readonly string[] BlockedNameParts =
    [
        "credential",
        "secret",
        "token",
        ".env",
        "auth.json",
        "id_rsa",
        "id_ed25519",
    ];

    public static IReadOnlyList<SlashCommandDto> Scan(ProviderKind provider, string? workspaceRoot, string? userHomeRoot)
    {
        var results = new List<SlashCommandDto>();
        var remaining = MaxFilesPerScan;

        switch (provider)
        {
            case ProviderKind.ClaudeCode:
                if (!string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    ScanMarkdownTree(workspaceRoot, Path.Combine(workspaceRoot, ".claude", "commands"), SlashCommandSources.Project, SlashCommandActions.Send, results, ref remaining);
                    ScanSkillsDirectory(workspaceRoot, Path.Combine(workspaceRoot, ".claude", "skills"), SlashCommandActions.Send, results, ref remaining);
                }

                if (!string.IsNullOrWhiteSpace(userHomeRoot))
                {
                    ScanMarkdownTree(userHomeRoot, Path.Combine(userHomeRoot, ".claude", "commands"), SlashCommandSources.User, SlashCommandActions.Send, results, ref remaining);
                    ScanSkillsDirectory(userHomeRoot, Path.Combine(userHomeRoot, ".claude", "skills"), SlashCommandActions.Send, results, ref remaining);
                }

                break;

            case ProviderKind.Codex:
                if (!string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    ScanSkillsDirectory(workspaceRoot, Path.Combine(workspaceRoot, ".agents", "skills"), SlashCommandActions.Terminal, results, ref remaining);
                    ScanSkillsDirectory(workspaceRoot, Path.Combine(workspaceRoot, ".codex", "skills"), SlashCommandActions.Terminal, results, ref remaining);
                }

                if (!string.IsNullOrWhiteSpace(userHomeRoot))
                {
                    ScanFlatMarkdownPrompts(userHomeRoot, Path.Combine(userHomeRoot, ".codex", "prompts"), SlashCommandSources.User, SlashCommandActions.Terminal, results, ref remaining);
                    ScanSkillsDirectory(userHomeRoot, Path.Combine(userHomeRoot, ".agents", "skills"), SlashCommandActions.Terminal, results, ref remaining);
                    ScanSkillsDirectory(userHomeRoot, Path.Combine(userHomeRoot, ".codex", "skills"), SlashCommandActions.Terminal, results, ref remaining);
                }

                break;

            case ProviderKind.GeminiCli:
                if (!string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    ScanTomlTree(workspaceRoot, Path.Combine(workspaceRoot, ".gemini", "commands"), SlashCommandSources.Project, SlashCommandActions.Terminal, results, ref remaining);
                    ScanSkillsDirectory(workspaceRoot, Path.Combine(workspaceRoot, ".agents", "skills"), SlashCommandActions.Terminal, results, ref remaining);
                    ScanMarkdownTree(workspaceRoot, Path.Combine(workspaceRoot, ".agents", "workflows"), SlashCommandSources.Project, SlashCommandActions.Terminal, results, ref remaining);
                }

                if (!string.IsNullOrWhiteSpace(userHomeRoot))
                {
                    ScanTomlTree(userHomeRoot, Path.Combine(userHomeRoot, ".gemini", "commands"), SlashCommandSources.User, SlashCommandActions.Terminal, results, ref remaining);
                    ScanSkillsDirectory(userHomeRoot, Path.Combine(userHomeRoot, ".agents", "skills"), SlashCommandActions.Terminal, results, ref remaining);
                    ScanMarkdownTree(userHomeRoot, Path.Combine(userHomeRoot, ".agents", "workflows"), SlashCommandSources.User, SlashCommandActions.Terminal, results, ref remaining);
                }

                break;
        }

        return results;
    }

    private static void ScanMarkdownTree(string boundaryRoot, string commandsRoot, string source, string action, List<SlashCommandDto> results, ref int remaining)
    {
        if (remaining <= 0 || !TryResolveSafeDirectory(boundaryRoot, commandsRoot, out var canonicalBoundary, out var canonicalRoot))
        {
            return;
        }

        foreach (var file in EnumerateSafeFiles(canonicalBoundary, canonicalRoot, ".md", MaxDirectoryDepth, ref remaining))
        {
            var rel = Path.GetRelativePath(canonicalRoot, file);
            var stem = Path.ChangeExtension(rel, null);
            if (string.IsNullOrWhiteSpace(stem))
            {
                continue;
            }

            var fallbackName = stem.Replace('\\', ':').Replace('/', ':').Trim(':');
            if (!TryReadMarkdownMetadata(file, out var meta))
            {
                continue;
            }

            var name = NormalizeName(meta.Name) ?? NormalizeName(fallbackName);
            if (name is null)
            {
                continue;
            }

            results.Add(new SlashCommandDto(
                name,
                meta.Description ?? DefaultDescription(source, name),
                meta.ArgumentHint,
                source,
                action));
        }
    }

    private static void ScanFlatMarkdownPrompts(string boundaryRoot, string promptsRoot, string source, string action, List<SlashCommandDto> results, ref int remaining)
    {
        if (remaining <= 0 || !TryResolveSafeDirectory(boundaryRoot, promptsRoot, out var canonicalBoundary, out var canonicalRoot))
        {
            return;
        }

        foreach (var file in EnumerateSafeFiles(canonicalBoundary, canonicalRoot, ".md", maxDepth: 0, ref remaining))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrWhiteSpace(stem))
            {
                continue;
            }

            if (!TryReadMarkdownMetadata(file, out var meta))
            {
                continue;
            }

            var name = NormalizeName(meta.Name) ?? NormalizeName("prompts:" + stem);
            if (name is null)
            {
                continue;
            }

            results.Add(new SlashCommandDto(
                name,
                meta.Description ?? "Custom prompt.",
                meta.ArgumentHint,
                source,
                action));
        }
    }

    private static void ScanSkillsDirectory(string boundaryRoot, string skillsRoot, string action, List<SlashCommandDto> results, ref int remaining)
    {
        if (remaining <= 0 || !TryResolveSafeDirectory(boundaryRoot, skillsRoot, out var canonicalBoundary, out var canonicalRoot))
        {
            return;
        }

        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.EnumerateDirectories(canonicalRoot).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var dir in subDirs)
        {
            if (remaining <= 0)
            {
                break;
            }

            if (!IsPathInsideBoundary(canonicalBoundary, dir, isDirectory: true, out var safeDir))
            {
                continue;
            }

            var skillFile = Path.Combine(safeDir, "SKILL.md");
            if (!File.Exists(skillFile))
            {
                continue;
            }

            if (!IsPathInsideBoundary(canonicalBoundary, skillFile, isDirectory: false, out var safeFile))
            {
                continue;
            }

            if (IsCredentialFileName(Path.GetFileName(safeFile)))
            {
                continue;
            }

            remaining--;
            if (!TryReadMarkdownMetadata(safeFile, out var meta))
            {
                continue;
            }

            var folderName = Path.GetFileName(safeDir);
            var name = NormalizeName(meta.Name) ?? NormalizeName(folderName);
            if (name is null)
            {
                continue;
            }

            results.Add(new SlashCommandDto(
                name,
                meta.Description ?? "Installed skill.",
                meta.ArgumentHint,
                SlashCommandSources.Skill,
                action));
        }
    }

    private static void ScanTomlTree(string boundaryRoot, string commandsRoot, string source, string action, List<SlashCommandDto> results, ref int remaining)
    {
        if (remaining <= 0 || !TryResolveSafeDirectory(boundaryRoot, commandsRoot, out var canonicalBoundary, out var canonicalRoot))
        {
            return;
        }

        foreach (var file in EnumerateSafeFiles(canonicalBoundary, canonicalRoot, ".toml", MaxDirectoryDepth, ref remaining))
        {
            var rel = Path.GetRelativePath(canonicalRoot, file);
            var stem = Path.ChangeExtension(rel, null);
            if (string.IsNullOrWhiteSpace(stem))
            {
                continue;
            }

            var fallbackName = stem.Replace('\\', ':').Replace('/', ':').Trim(':');
            if (!TryReadTomlMetadata(file, out var meta))
            {
                continue;
            }

            var name = NormalizeName(meta.Name) ?? NormalizeName(fallbackName);
            if (name is null)
            {
                continue;
            }

            results.Add(new SlashCommandDto(
                name,
                meta.Description ?? DefaultDescription(source, name),
                meta.ArgumentHint,
                source,
                action));
        }
    }

    private static List<string> EnumerateSafeFiles(string canonicalBoundary, string rootDir, string extension, int maxDepth, ref int remaining)
    {
        var files = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootDir, 0));

        while (queue.Count > 0 && remaining > 0)
        {
            var (dir, depth) = queue.Dequeue();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (remaining <= 0)
                {
                    break;
                }

                if (Directory.Exists(entry))
                {
                    if (depth < maxDepth && IsPathInsideBoundary(canonicalBoundary, entry, isDirectory: true, out var safeSubDir))
                    {
                        queue.Enqueue((safeSubDir, depth + 1));
                    }

                    continue;
                }

                var fileName = Path.GetFileName(entry);
                if (!entry.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || IsCredentialFileName(fileName))
                {
                    continue;
                }

                if (!IsPathInsideBoundary(canonicalBoundary, entry, isDirectory: false, out var safeFile))
                {
                    continue;
                }

                remaining--;
                files.Add(safeFile);
            }
        }

        return files;
    }

    private static bool TryResolveSafeDirectory(string boundaryRoot, string targetDir, out string canonicalBoundary, out string canonicalTarget)
    {
        canonicalBoundary = string.Empty;
        canonicalTarget = string.Empty;
        if (!Directory.Exists(boundaryRoot) || !Directory.Exists(targetDir))
        {
            return false;
        }

        try
        {
            var boundaryInfo = new DirectoryInfo(boundaryRoot);
            var resolvedBoundary = boundaryInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? boundaryInfo.FullName;
            canonicalBoundary = NormalizeBoundary(Path.GetFullPath(resolvedBoundary));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        if (!IsPathInsideBoundary(canonicalBoundary, targetDir, isDirectory: true, out var safeTarget))
        {
            return false;
        }

        // Verify every intermediate directory between boundaryRoot and targetDir does not escape via symlink.
        var relative = Path.GetRelativePath(canonicalBoundary.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Path.GetFullPath(targetDir));
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return false;
        }

        var cursor = canonicalBoundary.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cursor = Path.Combine(cursor, part);
            if (!IsPathInsideBoundary(canonicalBoundary, cursor, isDirectory: true, out _))
            {
                return false;
            }
        }

        canonicalTarget = safeTarget;
        return true;
    }

    private static bool IsPathInsideBoundary(string canonicalBoundary, string candidate, bool isDirectory, out string resolvedFullPath)
    {
        resolvedFullPath = string.Empty;
        try
        {
            FileSystemInfo info = isDirectory ? new DirectoryInfo(candidate) : new FileInfo(candidate);
            if (!info.Exists)
            {
                return false;
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.FullName;
            var full = Path.GetFullPath(target);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var boundaryWithoutSlash = canonicalBoundary.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(full, boundaryWithoutSlash, comparison) && !full.StartsWith(canonicalBoundary, comparison))
            {
                return false;
            }

            resolvedFullPath = full;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string NormalizeBoundary(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed + Path.DirectorySeparatorChar;
    }

    private static bool IsCredentialFileName(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".pem", StringComparison.Ordinal) || lower.EndsWith(".key", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var blocked in BlockedNameParts)
        {
            if (lower.Contains(blocked, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal sealed record FrontMatterMetadata(string? Name, string? Description, string? ArgumentHint);

    private static bool TryReadMarkdownMetadata(string path, out FrontMatterMetadata metadata)
    {
        metadata = new FrontMatterMetadata(null, null, null);
        if (!TryReadHeaderText(path, out var text))
        {
            return false;
        }

        metadata = ParseYamlFrontMatter(text);
        return true;
    }

    private static bool TryReadTomlMetadata(string path, out FrontMatterMetadata metadata)
    {
        metadata = new FrontMatterMetadata(null, null, null);
        if (!TryReadHeaderText(path, out var text))
        {
            return false;
        }

        metadata = ParseTomlHeader(text);
        return true;
    }

    private static bool TryReadHeaderText(string path, out string text)
    {
        text = string.Empty;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return false;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[MaxHeaderChars];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            text = new string(buffer, 0, read);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static FrontMatterMetadata ParseYamlFrontMatter(string text)
    {
        var lines = text.Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return new FrontMatterMetadata(null, null, null);
        }

        string? name = null;
        string? description = null;
        string? argumentHint = null;

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Trim() == "---" || line.Trim() == "...")
            {
                break;
            }

            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == '#')
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = Unquote(line[(colon + 1)..].Trim());
            if (string.IsNullOrWhiteSpace(value) || value is "|" or ">" or "|-" or ">-")
            {
                continue;
            }

            if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                name ??= value;
            }
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                description ??= Truncate(value, MaxDescriptionLength);
            }
            else if (key.Equals("argument-hint", StringComparison.OrdinalIgnoreCase)
                || key.Equals("argumentHint", StringComparison.OrdinalIgnoreCase)
                || key.Equals("argument_hint", StringComparison.OrdinalIgnoreCase))
            {
                argumentHint ??= Truncate(value, MaxHintLength);
            }
        }

        return new FrontMatterMetadata(name, description, argumentHint);
    }

    internal static FrontMatterMetadata ParseTomlHeader(string text)
    {
        string? name = null;
        string? description = null;
        string? argumentHint = null;
        var inTable = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line[0] == '[')
            {
                inTable = true;
                continue;
            }

            if (inTable)
            {
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            if (!key.Equals("name", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("description", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("argument_hint", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("argumentHint", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = ParseTomlSingleLineString(line[(eq + 1)..].Trim());
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                name ??= value;
            }
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                description ??= Truncate(value, MaxDescriptionLength);
            }
            else
            {
                argumentHint ??= Truncate(value, MaxHintLength);
            }
        }

        return new FrontMatterMetadata(name, description, argumentHint);
    }

    private static string? ParseTomlSingleLineString(string raw)
    {
        if (raw.StartsWith("\"\"\"", StringComparison.Ordinal) || raw.StartsWith("'''", StringComparison.Ordinal))
        {
            return null;
        }

        if (raw.Length >= 2 && raw[0] == '"')
        {
            var sb = new StringBuilder();
            for (var i = 1; i < raw.Length; i++)
            {
                if (raw[i] == '\\' && i + 1 < raw.Length)
                {
                    i++;
                    sb.Append(raw[i] switch
                    {
                        'n' => ' ',
                        't' => ' ',
                        '"' => '"',
                        '\\' => '\\',
                        _ => raw[i],
                    });
                    continue;
                }

                if (raw[i] == '"')
                {
                    return sb.ToString().Trim();
                }

                sb.Append(raw[i]);
            }

            return null;
        }

        if (raw.Length >= 2 && raw[0] == '\'')
        {
            var end = raw.IndexOf('\'', 1);
            return end > 1 ? raw[1..end].Trim() : null;
        }

        return null;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }

        return value;
    }

    private static string? NormalizeName(string? raw)
    {
        var trimmed = raw?.Trim().TrimStart('/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        // Reject names containing whitespace or control characters.
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return null;
            }
        }

        return trimmed.Length > 64 ? trimmed[..64] : trimmed;
    }

    private static string DefaultDescription(string source, string name) =>
        source == SlashCommandSources.Project ? $"Project command /{name}." : $"User command /{name}.";

    private static string Truncate(string value, int maxLength)
    {
        var collapsed = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= maxLength ? collapsed : collapsed[..(maxLength - 1)].TrimEnd() + "…";
    }
}
