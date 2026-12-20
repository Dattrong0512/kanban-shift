using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Automation;

internal sealed record SkillSuggestionContent(
    string Name,
    string Description,
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Providers,
    string Body,
    string RawMarkdown);

internal sealed record HookSuggestionContent(
    string Name,
    string Event,
    string Step,
    string Command,
    bool Script,
    string? ScriptPath,
    int Timeout,
    int Order,
    bool Blocking,
    bool RepoRoot);

internal sealed record McpToolDefinitionContent(
    string Endpoint,
    int Timeout);

internal sealed record McpSuggestionContent(
    string Name,
    string? Description,
    McpToolDefinitionContent Definition);

internal sealed record VerificationSuggestionContent(
    string Name,
    string Command,
    string Cwd,
    int TimeoutSeconds,
    bool Required);

internal sealed record PermissionSuggestionContent(
    string Decision,
    string Kind,
    string Pattern);

internal sealed record ParsedHookSuggestion(
    string Name,
    string SourcePath,
    string SourceHash,
    HookSuggestionContent? Content,
    Rule? Rule,
    string? ValidationError);

internal sealed record ParsedSkillSuggestion(
    string Name,
    string SourcePath,
    string SourceHash,
    SkillSuggestionContent? Content,
    Rule? Rule,
    string? ValidationError);

internal sealed record ParsedMcpSuggestion(
    string Name,
    string SourcePath,
    string SourceHash,
    McpSuggestionContent? Content,
    Rule? Rule,
    string? ValidationError);

internal sealed record ParsedVerificationSuggestion(
    string Name,
    string SourcePath,
    string SourceHash,
    VerificationSuggestionContent? Content,
    RepoVerificationSuggestion? Valid,
    string? ValidationError);

internal sealed record ParsedPermissionSuggestion(
    string Name,
    string SourcePath,
    string SourceHash,
    PermissionSuggestionContent? Content,
    RepoPermissionSuggestion? Valid,
    string? ValidationError);

/// <summary>
/// Reads and validates repository manifests strictly from <c>&lt;projectRepoRoot&gt;/.kanbanshift/</c> (never ticket worktrees),
/// enforcing strict UTF-8, 64 KiB file size limits, reparse-point rejection on every path segment, 32-entry limits,
/// secret redaction checks, and deterministic SHA-256 provenance hashing (D10, D14, D15, D24, D25).
/// </summary>
internal sealed class RepositoryManifestReader(
    IProjectsFacade projects,
    IHookPolicy hookPolicy,
    SecretRedactor redactor) : IRepositoryManifestReader
{
    public const int MaxFileBytes = 65_536;
    public const int MaxEntries = 32;
    public const int MaxSkillBodyLength = 16_000;
    public const int MaxDescriptionLength = 200;
    public const string ManifestDirName = ".kanbanshift";
    public const string SkillsDirName = "skills";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string DigestBytes(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    internal static string NormalizePermissionPattern(string pattern) =>
        string.Join(' ', pattern.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    internal static string FormatPermissionRuleName(string decision, string kind, string normalizedPattern) =>
        $"{decision}:{kind}:{normalizedPattern}";

    internal static string NormalizeLineEndings(string text) =>
        text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static IReadOnlyList<string> SplitScopeTokens(string tokenList)
    {
        if (string.IsNullOrWhiteSpace(tokenList) || tokenList.Trim() == "*")
        {
            return ["*"];
        }

        var parts = tokenList
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        return parts.Count == 0 ? ["*"] : parts;
    }

    internal static string JoinScopeTokens(IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0 || tokens.Any(t => t == "*"))
        {
            return "*";
        }

        return string.Join(',', tokens.Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal));
    }

    internal static string StripFrontmatter(string markdown)
    {
        var normalized = NormalizeLineEndings(markdown);
        var lines = normalized.Split('\n');
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            for (var i = 1; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed is "---" or "...")
                {
                    return string.Join('\n', lines.Skip(i + 1)).Trim();
                }
            }
        }

        return normalized.Trim();
    }

    internal static string RenderSkillMarkdown(string description, IReadOnlyList<string> steps, IReadOnlyList<string> providers, string instructionsBody)
    {
        var normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? string.Empty
            : AutomationStore.NormalizeSkillDescription(description);
        var sb = new StringBuilder();
        sb.Append("---\n");
        if (normalizedDescription.Length > 0)
        {
            sb.Append("description: ").Append(FormatYamlDoubleQuoted(normalizedDescription)).Append('\n');
        }

        AppendYamlScopeField(sb, "steps", steps);
        AppendYamlScopeField(sb, "providers", providers);
        sb.Append("---\n\n");
        sb.Append(NormalizeLineEndings(instructionsBody).Trim());
        sb.Append('\n');
        return sb.ToString();
    }

    private static void AppendYamlScopeField(StringBuilder sb, string key, IReadOnlyList<string> values)
    {
        if (values.Count == 0 || values.Any(v => v == "*"))
        {
            sb.Append(key).Append(": \"*\"\n");
            return;
        }

        sb.Append(key).Append(":\n");
        foreach (var value in values.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
        {
            sb.Append("  - ").Append(value).Append('\n');
        }
    }

    internal static bool TryParseSkillForComparison(
        string rawMarkdown,
        out string description,
        out IReadOnlyList<string> steps,
        out IReadOnlyList<string> providers,
        out string body)
    {
        var parsed = ParseSkillMarkdown(rawMarkdown);
        if (parsed.Error is not null || NormalizeLineEndings(rawMarkdown).Length > MaxSkillBodyLength)
        {
            description = string.Empty;
            steps = [];
            providers = [];
            body = string.Empty;
            return false;
        }

        description = parsed.Description;
        steps = parsed.Steps;
        providers = parsed.Providers;
        body = parsed.Body;
        return true;
    }

    private static string FormatYamlDoubleQuoted(string value)
    {
        var singleLine = value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Trim();
        var escaped = singleLine.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    public async Task<IReadOnlyList<RepoVerificationSuggestion>> ReadValidVerificationSuggestionsAsync(string projectId, CancellationToken ct = default)
    {
        var repoRoot = await ResolveRepoRootAsync(projectId, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return [];
        }

        var parsed = await ReadVerificationAsync(repoRoot, ct).ConfigureAwait(false);
        return [.. parsed.Where(p => p.Valid is not null && p.ValidationError is null).Select(p => p.Valid!)];
    }

    public async Task<IReadOnlyList<RepoPermissionSuggestion>> ReadValidPermissionSuggestionsAsync(string projectId, CancellationToken ct = default)
    {
        var repoRoot = await ResolveRepoRootAsync(projectId, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return [];
        }

        var parsed = await ReadPermissionsAsync(repoRoot, ct, projectId).ConfigureAwait(false);
        return [.. parsed.Where(p => p.Valid is not null && p.ValidationError is null).Select(p => p.Valid!)];
    }

    internal async Task<List<Rule>> ReadValidHookRulesAsync(string projectId, CancellationToken ct)
    {
        var repoRoot = await ResolveRepoRootAsync(projectId, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return [];
        }

        var parsed = await ReadHooksAsync(repoRoot, ct).ConfigureAwait(false);
        return [.. parsed.Where(p => p.Rule is not null && p.ValidationError is null).Select(p => p.Rule!)];
    }

    internal async Task<List<Rule>> ReadValidSkillRulesAsync(string projectId, CancellationToken ct)
    {
        var repoRoot = await ResolveRepoRootAsync(projectId, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return [];
        }

        var parsed = await ReadSkillsAsync(repoRoot, ct).ConfigureAwait(false);
        return [.. parsed.Where(p => p.Rule is not null && p.ValidationError is null).Select(p => p.Rule!)];
    }

    internal async Task<List<Rule>> ReadValidMcpRulesAsync(string projectId, CancellationToken ct)
    {
        var repoRoot = await ResolveRepoRootAsync(projectId, ct).ConfigureAwait(false);
        if (repoRoot is null)
        {
            return [];
        }

        var parsed = await ReadMcpAsync(repoRoot, ct).ConfigureAwait(false);
        return [.. parsed.Where(p => p.Rule is not null && p.ValidationError is null).Select(p => p.Rule!)];
    }

    internal async Task<List<Rule>> ReadValidAutomationRulesAsync(string projectId, string kind, CancellationToken ct) =>
        kind switch
        {
            "hook" => await ReadValidHookRulesAsync(projectId, ct).ConfigureAwait(false),
            "skill" => await ReadValidSkillRulesAsync(projectId, ct).ConfigureAwait(false),
            "mcp" => await ReadValidMcpRulesAsync(projectId, ct).ConfigureAwait(false),
            _ => [],
        };

    private async Task<string?> ResolveRepoRootAsync(string projectId, CancellationToken ct) =>
        (await projects.GetAsync(projectId, ct).ConfigureAwait(false))?.RepoPath;

    internal static (bool Exists, string? FullPath, string? Error) InspectManifestDirectory(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
        {
            return (false, null, null);
        }

        var candidate = Path.Combine(repoRoot, ManifestDirName);
        if (!Path.Exists(candidate))
        {
            return (false, null, null);
        }

        if (!PathContainment.TryResolveInsideRoot(repoRoot, ManifestDirName, out var fullPath, allowRoot: false))
        {
            return (true, null, ".kanbanshift cannot be a symbolic link or reparse point.");
        }

        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return (true, null, ".kanbanshift cannot be a symbolic link or reparse point.");
            }

            if ((attrs & FileAttributes.Directory) == 0)
            {
                return (true, null, ".kanbanshift must be an ordinary directory, not a file.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (true, null, "Could not inspect .kanbanshift directory.");
        }

        return (true, fullPath, null);
    }

    internal async Task<(bool Exists, string? Text, string? Error)> ReadBoundedFileAsync(string repoRoot, string relativePath, CancellationToken ct)
    {
        if (!PathContainment.TryResolveInsideRoot(repoRoot, relativePath, out var fullPath, allowRoot: false))
        {
            return (true, null, "Manifest path escapes the repository root or traverses a symbolic link or reparse point.");
        }

        if (!Path.Exists(fullPath))
        {
            return (false, null, null);
        }

        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return (true, null, "Manifest files cannot be symbolic links or reparse points.");
            }

            if ((attrs & FileAttributes.Directory) != 0)
            {
                return (true, null, "Manifest path must be an ordinary file, not a directory.");
            }

            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan | FileOptions.Asynchronous);
            if (stream.Length > MaxFileBytes)
            {
                return (true, null, "Manifest file exceeds the 64 KiB maximum size.");
            }

            var buffer = new byte[MaxFileBytes + 1];
            var total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxFileBytes)
                {
                    return (true, null, "Manifest file exceeds the 64 KiB maximum size.");
                }
            }

            string text;
            try
            {
                text = StrictUtf8.GetString(buffer, 0, total);
            }
            catch (DecoderFallbackException)
            {
                return (true, null, "Manifest file must be valid UTF-8 text.");
            }

            if (text.Contains('\0', StringComparison.Ordinal))
            {
                return (true, null, "Manifest file must not contain NUL bytes.");
            }

            if (redactor.Redact(text) != text)
            {
                return (true, null, "Manifest file contains a detected secret or credential pattern and was rejected.");
            }

            return (true, text, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (true, null, "Could not read manifest file safely.");
        }
    }

    internal async Task<List<ParsedHookSuggestion>> ReadHooksAsync(string repoRoot, CancellationToken ct)
    {
        const string sourcePath = ".kanbanshift/hooks.json";
        var dir = InspectManifestDirectory(repoRoot);
        if (!dir.Exists)
        {
            return [];
        }

        if (dir.Error is not null)
        {
            return [new ParsedHookSuggestion("hooks.json", sourcePath, string.Empty, null, null, dir.Error)];
        }

        var file = await ReadBoundedFileAsync(repoRoot, sourcePath, ct).ConfigureAwait(false);
        if (!file.Exists)
        {
            return [];
        }

        if (file.Error is not null || file.Text is null)
        {
            return [new ParsedHookSuggestion("hooks.json", sourcePath, string.Empty, null, null, file.Error ?? "Could not read hooks.json.")];
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(file.Text.TrimStart('\uFEFF'));
        }
        catch (JsonException)
        {
            return [new ParsedHookSuggestion("hooks.json", sourcePath, string.Empty, null, null, "hooks.json is not valid JSON.")];
        }

        using (doc)
        {
            JsonElement array;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                array = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                     && doc.RootElement.TryGetProperty("hooks", out var hooksProp)
                     && hooksProp.ValueKind == JsonValueKind.Array)
            {
                array = hooksProp;
            }
            else
            {
                return [new ParsedHookSuggestion("hooks.json", sourcePath, string.Empty, null, null,
                    "hooks.json must be a JSON array or an object containing a \"hooks\" array.")];
            }

            if (array.GetArrayLength() > MaxEntries)
            {
                return [new ParsedHookSuggestion("hooks.json", sourcePath, string.Empty, null, null,
                    $"hooks.json exceeds the maximum of {MaxEntries} entries.")];
            }

            var results = new List<ParsedHookSuggestion>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                var fallbackName = $"hook[{index}]";
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    results.Add(new ParsedHookSuggestion(fallbackName, sourcePath, string.Empty, null, null, "Hook entry must be a JSON object."));
                    continue;
                }

                if (!TryGetString(element, "name", out var name) || string.IsNullOrWhiteSpace(name))
                {
                    results.Add(new ParsedHookSuggestion(fallbackName, sourcePath, string.Empty, null, null, "Hook entry is missing a valid name."));
                    continue;
                }

                if (!AutomationStore.IsValidRuleName(name))
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Hook name must start with a letter and contain only letters, digits, hyphens, or underscores (max 64 chars)."));
                    continue;
                }

                if (!names.Add(name))
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null, $"Duplicate hook name '{name}' in hooks.json."));
                    continue;
                }

                if (!TryGetString(element, "event", out var evt) || !AutomationStore.IsValidHookEvent(evt))
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null, "Hook entry specifies an unsupported lifecycle event."));
                    continue;
                }

                var step = "*";
                if (element.TryGetProperty("step", out var stepProp) && stepProp.ValueKind != JsonValueKind.Null)
                {
                    if (stepProp.ValueKind != JsonValueKind.String)
                    {
                        results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null, "Hook step must be '*' or a workflow step name."));
                        continue;
                    }

                    var rawStep = stepProp.GetString()!.Trim();
                    if (rawStep != "*")
                    {
                        if (!WorkflowStepCatalog.TryParse(rawStep, out var stepMeta))
                        {
                            results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null, $"Hook step '{rawStep}' is not a valid workflow step."));
                            continue;
                        }

                        step = stepMeta.Name;
                    }
                }

                if (!TryGetOptionalBool(element, "script", false, out var script)
                    || !TryGetOptionalInt(element, "timeout", 60, out var timeout)
                    || !TryGetOptionalInt(element, "order", 10, out var order)
                    || !TryGetOptionalBool(element, "blocking", false, out var blocking)
                    || !TryGetOptionalBool(element, "repoRoot", false, out var repoRootFlag))
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Hook entry has an invalid type for script, timeout, order, blocking, or repoRoot."));
                    continue;
                }

                string? inlineCommand = null;
                if (element.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind != JsonValueKind.Null)
                {
                    if (cmdProp.ValueKind != JsonValueKind.String)
                    {
                        results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null, "Hook command must be a string."));
                        continue;
                    }

                    inlineCommand = cmdProp.GetString();
                }

                if (script == (inlineCommand is not null))
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Hook entry must specify either an inline 'command' or 'script: true', but not both."));
                    continue;
                }

                if (timeout is < 1 or > 300 || order is < 0 or > 999)
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Hook timeout must be 1–300 seconds and order must be 0–999."));
                    continue;
                }

                if (blocking && !evt.StartsWith("Before", StringComparison.Ordinal))
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Only Before* lifecycle events can be blocking."));
                    continue;
                }

                string rawSource;
                string? scriptPath = null;
                if (script)
                {
                    scriptPath = $".kanbanshift/{name}.cmd";
                    var scriptFile = await ReadBoundedFileAsync(repoRoot, scriptPath, ct).ConfigureAwait(false);
                    if (!scriptFile.Exists)
                    {
                        results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                            $"Referenced hook script '{scriptPath}' was not found."));
                        continue;
                    }

                    if (scriptFile.Error is not null || scriptFile.Text is null)
                    {
                        results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                            scriptFile.Error ?? $"Could not read '{scriptPath}'."));
                        continue;
                    }

                    rawSource = scriptFile.Text;
                }
                else
                {
                    rawSource = inlineCommand!;
                }

                var command = rawSource.TrimStart('\uFEFF').TrimEnd('\r', '\n');
                if (string.IsNullOrWhiteSpace(command) || command.Length > MaxSkillBodyLength)
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Hook command must be non-empty and at most 16,000 characters."));
                    continue;
                }

                if (redactor.Redact(command) != command)
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Hook command contains a detected secret or credential pattern."));
                    continue;
                }

                if (!AutomationStore.AllowedCommand(command) || !hookPolicy.CanRun(command, repoRoot))
                {
                    results.Add(new ParsedHookSuggestion(name, sourcePath, string.Empty, null, null,
                        "Hook command is not permitted by KanbanShift's safe inline command policy (D15/D25)."));
                    continue;
                }

                var canonicalDigestInput = JsonSerializer.Serialize(new
                {
                    name,
                    @event = evt,
                    step,
                    command = script ? null : inlineCommand,
                    script,
                    timeout,
                    order,
                    blocking,
                    repoRoot = repoRootFlag,
                }, EventEnvelope.Json) + "\0" + rawSource;
                var sourceHash = Digest(canonicalDigestInput);
                var content = new HookSuggestionContent(name, evt, step, command, script, scriptPath, timeout, order, blocking, repoRootFlag);
                var rule = new Rule("hook", name, command, evt, step, "*", order, timeout, blocking, false, repoRootFlag, sourceHash);
                results.Add(new ParsedHookSuggestion(name, sourcePath, sourceHash, content, rule, null));
            }

            return results;
        }
    }

    internal async Task<List<ParsedSkillSuggestion>> ReadSkillsAsync(string repoRoot, CancellationToken ct)
    {
        const string skillsRelDir = ".kanbanshift/skills";
        var dir = InspectManifestDirectory(repoRoot);
        if (!dir.Exists)
        {
            return [];
        }

        if (dir.Error is not null)
        {
            return [new ParsedSkillSuggestion("skills", skillsRelDir, string.Empty, null, null, dir.Error)];
        }

        var skillsCandidate = Path.Combine(dir.FullPath!, SkillsDirName);
        if (!Path.Exists(skillsCandidate))
        {
            return [];
        }

        if (!PathContainment.TryResolveInsideRoot(repoRoot, skillsRelDir, out var resolvedSkillsDir, allowRoot: false))
        {
            return [new ParsedSkillSuggestion("skills", skillsRelDir, string.Empty, null, null,
                ".kanbanshift/skills cannot be a symbolic link or reparse point.")];
        }

        try
        {
            var attrs = File.GetAttributes(resolvedSkillsDir);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return [new ParsedSkillSuggestion("skills", skillsRelDir, string.Empty, null, null,
                    ".kanbanshift/skills cannot be a symbolic link or reparse point.")];
            }

            if ((attrs & FileAttributes.Directory) == 0)
            {
                return [new ParsedSkillSuggestion("skills", skillsRelDir, string.Empty, null, null,
                    ".kanbanshift/skills must be an ordinary directory, not a file.")];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [new ParsedSkillSuggestion("skills", skillsRelDir, string.Empty, null, null,
                "Could not inspect .kanbanshift/skills directory.")];
        }

        List<string> markdownEntries;
        try
        {
            markdownEntries = Directory
                .EnumerateFileSystemEntries(resolvedSkillsDir)
                .Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [new ParsedSkillSuggestion("skills", skillsRelDir, string.Empty, null, null,
                "Could not list files in .kanbanshift/skills.")];
        }

        if (markdownEntries.Count > MaxEntries)
        {
            return [new ParsedSkillSuggestion("skills", skillsRelDir, string.Empty, null, null,
                $".kanbanshift/skills exceeds the maximum of {MaxEntries} skill files.")];
        }

        var results = new List<ParsedSkillSuggestion>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entryPath in markdownEntries)
        {
            var fileName = Path.GetFileName(entryPath);
            var relativePath = $"{skillsRelDir}/{fileName}";
            var name = Path.GetFileNameWithoutExtension(fileName);

            if (string.IsNullOrWhiteSpace(name) || !AutomationStore.IsValidRuleName(name))
            {
                results.Add(new ParsedSkillSuggestion(name.Length > 0 ? name : fileName, relativePath, string.Empty, null, null,
                    "Skill filename must start with a letter and contain only letters, digits, hyphens, or underscores (max 64 chars)."));
                continue;
            }

            if (!seenNames.Add(name))
            {
                results.Add(new ParsedSkillSuggestion(name, relativePath, string.Empty, null, null,
                    $"Duplicate skill name '{name}' in .kanbanshift/skills."));
                continue;
            }

            var file = await ReadBoundedFileAsync(repoRoot, relativePath, ct).ConfigureAwait(false);
            if (!file.Exists)
            {
                continue;
            }

            if (file.Error is not null || file.Text is null)
            {
                results.Add(new ParsedSkillSuggestion(name, relativePath, string.Empty, null, null,
                    file.Error ?? $"Could not read '{relativePath}'."));
                continue;
            }

            var parsed = ParseSkillMarkdown(file.Text);
            if (parsed.Error is not null)
            {
                results.Add(new ParsedSkillSuggestion(name, relativePath, string.Empty, null, null, parsed.Error));
                continue;
            }

            var normalizedMarkdown = NormalizeLineEndings(file.Text);
            if (normalizedMarkdown.Length > MaxSkillBodyLength)
            {
                results.Add(new ParsedSkillSuggestion(name, relativePath, string.Empty, null, null,
                    $"Skill file exceeds the {MaxSkillBodyLength:N0}-character limit."));
                continue;
            }

            var sourceHash = Digest(file.Text);
            var stepToken = JoinScopeTokens(parsed.Steps);
            var providerToken = JoinScopeTokens(parsed.Providers);
            var content = new SkillSuggestionContent(name, parsed.Description, parsed.Steps, parsed.Providers, parsed.Body, normalizedMarkdown);
            var rule = new Rule(
                "skill",
                name,
                parsed.Body,
                "BeforeStepStart",
                stepToken,
                providerToken,
                10,
                60,
                false,
                false,
                false,
                sourceHash,
                parsed.Description);
            results.Add(new ParsedSkillSuggestion(name, relativePath, sourceHash, content, rule, null));
        }

        return results;
    }

    internal async Task<List<ParsedVerificationSuggestion>> ReadVerificationAsync(string repoRoot, CancellationToken ct)
    {
        const string sourcePath = ".kanbanshift/verification.json";
        var dir = InspectManifestDirectory(repoRoot);
        if (!dir.Exists)
        {
            return [];
        }

        if (dir.Error is not null)
        {
            return [new ParsedVerificationSuggestion("verification.json", sourcePath, string.Empty, null, null, dir.Error)];
        }

        var file = await ReadBoundedFileAsync(repoRoot, sourcePath, ct).ConfigureAwait(false);
        if (!file.Exists)
        {
            return [];
        }

        if (file.Error is not null || file.Text is null)
        {
            return [new ParsedVerificationSuggestion("verification.json", sourcePath, string.Empty, null, null,
                file.Error ?? "Could not read verification.json.")];
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(file.Text.TrimStart('\uFEFF'));
        }
        catch (JsonException)
        {
            return [new ParsedVerificationSuggestion("verification.json", sourcePath, string.Empty, null, null,
                "verification.json is not valid JSON.")];
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("commands", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return [new ParsedVerificationSuggestion("verification.json", sourcePath, string.Empty, null, null,
                    "verification.json must be a JSON object with a \"commands\" array.")];
            }

            if (array.GetArrayLength() > MaxEntries)
            {
                return [new ParsedVerificationSuggestion("verification.json", sourcePath, string.Empty, null, null,
                    $"verification.json exceeds the maximum of {MaxEntries} entries.")];
            }

            var results = new List<ParsedVerificationSuggestion>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                var fallbackName = $"command[{index}]";
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    results.Add(new ParsedVerificationSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "Verification command entry must be a JSON object."));
                    continue;
                }

                if (!TryGetString(element, "name", out var rawName))
                {
                    results.Add(new ParsedVerificationSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "Verification command entry is missing a valid name."));
                    continue;
                }

                var name = rawName.Trim();
                if (name.Length is 0 or > 80 || name.IndexOfAny(['\r', '\n', '\0']) >= 0)
                {
                    results.Add(new ParsedVerificationSuggestion(name.Length > 0 ? name : fallbackName, sourcePath, string.Empty, null, null,
                        "Verification command name must be 1–80 single-line characters."));
                    continue;
                }

                if (!seenNames.Add(name))
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        $"Duplicate verification command name '{name}'."));
                    continue;
                }

                if (!TryGetString(element, "command", out var rawCommand))
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "Verification command entry is missing a valid command string."));
                    continue;
                }

                var command = rawCommand.Trim();
                if (command.Length is 0 or > 2000 || command.IndexOfAny(['\r', '\n', '\0']) >= 0)
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "Verification command text must be a single line of 1–2,000 characters."));
                    continue;
                }

                if (!TryGetOptionalInt(element, "timeoutSeconds", 600, out var timeoutSeconds)
                    || !TryGetOptionalBool(element, "required", true, out var required))
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "Verification command has an invalid type for timeoutSeconds or required."));
                    continue;
                }

                if (timeoutSeconds is < 5 or > 7200)
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "Verification timeoutSeconds must be between 5 and 7200 seconds."));
                    continue;
                }

                var rawCwd = string.Empty;
                if (element.TryGetProperty("cwd", out var cwdProp) && cwdProp.ValueKind != JsonValueKind.Null)
                {
                    if (cwdProp.ValueKind != JsonValueKind.String)
                    {
                        results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                            "Verification command cwd must be a relative folder path string."));
                        continue;
                    }

                    rawCwd = cwdProp.GetString() ?? string.Empty;
                }

                if (!TryNormalizeRelativeCwd(rawCwd, out var cwd))
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "Verification command cwd must be a relative path inside the workspace without '..' or drive letters."));
                    continue;
                }

                var commandKey = $"{command}\0{cwd}";
                if (!seenCommands.Add(commandKey))
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "Duplicate verification command and working directory in verification.json."));
                    continue;
                }

                if (redactor.Redact(name) != name || redactor.Redact(command) != command)
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "Verification command contains a detected secret or credential pattern."));
                    continue;
                }

                if (!hookPolicy.CanRun(command, repoRoot))
                {
                    results.Add(new ParsedVerificationSuggestion(name, sourcePath, string.Empty, null, null,
                        "This command is blocked by KanbanShift's always-denied command policy (D15/D26)."));
                    continue;
                }

                var sourceHash = Digest(JsonSerializer.Serialize(new
                {
                    name,
                    command,
                    cwd,
                    timeoutSeconds,
                    required,
                }, EventEnvelope.Json));
                var content = new VerificationSuggestionContent(name, command, cwd, timeoutSeconds, required);
                var valid = new RepoVerificationSuggestion(name, command, cwd, timeoutSeconds, required, sourceHash);
                results.Add(new ParsedVerificationSuggestion(name, sourcePath, sourceHash, content, valid, null));
            }

            return results;
        }
    }

    internal async Task<List<ParsedPermissionSuggestion>> ReadPermissionsAsync(string repoRoot, CancellationToken ct, string? projectId = null)
    {
        const string sourcePath = ".kanbanshift/permissions.json";
        var dir = InspectManifestDirectory(repoRoot);
        if (!dir.Exists)
        {
            return [];
        }

        if (dir.Error is not null)
        {
            return [new ParsedPermissionSuggestion("permissions.json", sourcePath, string.Empty, null, null, dir.Error)];
        }

        var file = await ReadBoundedFileAsync(repoRoot, sourcePath, ct).ConfigureAwait(false);
        if (!file.Exists)
        {
            return [];
        }

        if (file.Error is not null || file.Text is null)
        {
            return [new ParsedPermissionSuggestion("permissions.json", sourcePath, string.Empty, null, null,
                file.Error ?? "Could not read permissions.json.")];
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(file.Text.TrimStart('\uFEFF'));
        }
        catch (JsonException)
        {
            return [new ParsedPermissionSuggestion("permissions.json", sourcePath, string.Empty, null, null,
                "permissions.json is not valid JSON.")];
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("rules", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return [new ParsedPermissionSuggestion("permissions.json", sourcePath, string.Empty, null, null,
                    "permissions.json must be a JSON object with a \"rules\" array.")];
            }

            if (array.GetArrayLength() > MaxEntries)
            {
                return [new ParsedPermissionSuggestion("permissions.json", sourcePath, string.Empty, null, null,
                    $"permissions.json exceeds the maximum of {MaxEntries} entries.")];
            }

            var results = new List<ParsedPermissionSuggestion>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                var fallbackName = $"rule[{index}]";
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    results.Add(new ParsedPermissionSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "Permission rule entry must be a JSON object."));
                    continue;
                }

                if (!TryGetString(element, "decision", out var decision) || decision is not ("allow" or "deny"))
                {
                    results.Add(new ParsedPermissionSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "Permission rule decision must be 'allow' or 'deny'."));
                    continue;
                }

                if (!TryGetString(element, "kind", out var kind) || kind is not ("command" or "tool"))
                {
                    results.Add(new ParsedPermissionSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "Permission rule kind must be 'command' or 'tool'."));
                    continue;
                }

                if (!TryGetString(element, "pattern", out var rawPattern))
                {
                    results.Add(new ParsedPermissionSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "Permission rule pattern must be a non-empty string."));
                    continue;
                }

                if (rawPattern.IndexOfAny(['\r', '\n', '\0']) >= 0)
                {
                    results.Add(new ParsedPermissionSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "Permission rule pattern must be a single line."));
                    continue;
                }

                var normalized = NormalizePermissionPattern(rawPattern);
                var ruleName = normalized.Length > 0 ? FormatPermissionRuleName(decision, kind, normalized) : fallbackName;
                if (normalized.Length is 0 or > 500 || normalized == "*")
                {
                    results.Add(new ParsedPermissionSuggestion(ruleName, sourcePath, string.Empty, null, null,
                        "Permission rule pattern must be 1–500 characters and cannot be '*' alone."));
                    continue;
                }

                if (kind == "tool" && normalized.Contains(' ', StringComparison.Ordinal))
                {
                    results.Add(new ParsedPermissionSuggestion(ruleName, sourcePath, string.Empty, null, null,
                        "A tool permission rule must name a single tool without spaces."));
                    continue;
                }

                if (redactor.Redact(rawPattern) != rawPattern)
                {
                    results.Add(new ParsedPermissionSuggestion(ruleName, sourcePath, string.Empty, null, null,
                        "Permission rule pattern contains a detected secret or credential pattern."));
                    continue;
                }

                if (!seenKeys.Add(ruleName))
                {
                    results.Add(new ParsedPermissionSuggestion(ruleName, sourcePath, string.Empty, null, null,
                        $"Duplicate permission rule '{ruleName}' in permissions.json."));
                    continue;
                }

                if (decision == "allow" && kind == "command")
                {
                    var forbiddenReason = projectId is not null
                        ? await hookPolicy.ForbiddenAllowRuleReasonAsync(projectId, normalized, repoRoot, ct).ConfigureAwait(false)
                        : hookPolicy.ForbiddenAllowRuleReason(normalized, repoRoot);

                    if (forbiddenReason is not null)
                    {
                        results.Add(new ParsedPermissionSuggestion(ruleName, sourcePath, string.Empty, null, null,
                            "Built-in D15 denial rules cannot be overridden by a project allow rule while enabled."));
                        continue;
                    }
                }

                var sourceHash = Digest(JsonSerializer.Serialize(new
                {
                    decision,
                    kind,
                    pattern = normalized,
                }, EventEnvelope.Json));
                var content = new PermissionSuggestionContent(decision, kind, normalized);
                var valid = new RepoPermissionSuggestion(decision, kind, normalized, sourceHash);
                results.Add(new ParsedPermissionSuggestion(ruleName, sourcePath, sourceHash, content, valid, null));
            }

            return results;
        }
    }

    internal async Task<List<ParsedMcpSuggestion>> ReadMcpAsync(string repoRoot, CancellationToken ct)
    {
        const string sourcePath = ".kanbanshift/mcp.json";
        var dir = InspectManifestDirectory(repoRoot);
        if (!dir.Exists)
        {
            return [];
        }

        if (dir.Error is not null)
        {
            return [new ParsedMcpSuggestion("mcp.json", sourcePath, string.Empty, null, null, dir.Error)];
        }

        var file = await ReadBoundedFileAsync(repoRoot, sourcePath, ct).ConfigureAwait(false);
        if (!file.Exists)
        {
            return [];
        }

        if (file.Error is not null || file.Text is null)
        {
            return [new ParsedMcpSuggestion("mcp.json", sourcePath, string.Empty, null, null,
                file.Error ?? "Could not read mcp.json.")];
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(file.Text.TrimStart('\uFEFF'));
        }
        catch (JsonException)
        {
            return [new ParsedMcpSuggestion("mcp.json", sourcePath, string.Empty, null, null,
                "mcp.json is not valid JSON.")];
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("tools", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return [new ParsedMcpSuggestion("mcp.json", sourcePath, string.Empty, null, null,
                    "mcp.json must be a JSON object with a \"tools\" array.")];
            }

            if (array.GetArrayLength() > MaxEntries)
            {
                return [new ParsedMcpSuggestion("mcp.json", sourcePath, string.Empty, null, null,
                    $"mcp.json exceeds the maximum of {MaxEntries} entries.")];
            }

            var results = new List<ParsedMcpSuggestion>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                var fallbackName = $"tool[{index}]";
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    results.Add(new ParsedMcpSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "MCP tool entry must be a JSON object."));
                    continue;
                }

                if (!TryGetString(element, "name", out var name) || string.IsNullOrWhiteSpace(name))
                {
                    results.Add(new ParsedMcpSuggestion(fallbackName, sourcePath, string.Empty, null, null,
                        "MCP tool entry is missing a valid name."));
                    continue;
                }

                if (!AutomationStore.IsValidRuleName(name) || !AutomationStore.HasReadToolPrefix(name))
                {
                    results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                        "Project MCP tool name must start with get, list, search, or read and use only letters, digits, hyphens, or underscores (D14)."));
                    continue;
                }

                if (!seenNames.Add(name))
                {
                    results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                        $"Duplicate MCP tool name '{name}' in mcp.json."));
                    continue;
                }

                string? description = null;
                if (element.TryGetProperty("description", out var descProp) && descProp.ValueKind != JsonValueKind.Null)
                {
                    if (descProp.ValueKind != JsonValueKind.String)
                    {
                        results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                            "MCP tool description must be a string."));
                        continue;
                    }

                    var trimmedDesc = descProp.GetString()!.Trim();
                    if (trimmedDesc.Length > MaxDescriptionLength || trimmedDesc.IndexOfAny(['\r', '\n', '\0']) >= 0)
                    {
                        results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                            $"MCP tool description must be a single line of at most {MaxDescriptionLength} characters."));
                        continue;
                    }

                    if (redactor.Redact(trimmedDesc) != trimmedDesc)
                    {
                        results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                            "MCP tool description contains a detected secret or credential pattern."));
                        continue;
                    }

                    description = trimmedDesc.Length == 0 ? null : trimmedDesc;
                }

                if (!TryParseMcpDefinition(element, out var endpoint, out var timeout, out var defError))
                {
                    results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null, defError!));
                    continue;
                }

                if (timeout is < 1 or > 300)
                {
                    results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                        "MCP tool timeout must be between 1 and 300 seconds."));
                    continue;
                }

                if (redactor.Redact(endpoint!) != endpoint)
                {
                    results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                        "MCP tool endpoint contains a detected secret or credential pattern."));
                    continue;
                }

                if (!AutomationStore.ValidEndpoint(endpoint!))
                {
                    results.Add(new ParsedMcpSuggestion(name, sourcePath, string.Empty, null, null,
                        "MCP tool endpoint must be an HTTPS or loopback HTTP URL without credentials, query, fragment, or atlassian.com host (D14)."));
                    continue;
                }

                var defContent = new McpToolDefinitionContent(endpoint!, timeout);
                var sourceHash = Digest(JsonSerializer.Serialize(new
                {
                    name,
                    description,
                    definition = defContent,
                }, EventEnvelope.Json));
                var content = new McpSuggestionContent(name, description, defContent);
                var rule = new Rule("mcp", name, endpoint!, "BeforeStepStart", "*", "*", 10, timeout, false, false, false, sourceHash, description);
                results.Add(new ParsedMcpSuggestion(name, sourcePath, sourceHash, content, rule, null));
            }

            return results;
        }
    }

    private static bool TryParseMcpDefinition(JsonElement element, out string? endpoint, out int timeout, out string? error)
    {
        endpoint = null;
        timeout = 60;
        error = null;

        if (element.TryGetProperty("definition", out var defProp) && defProp.ValueKind != JsonValueKind.Null)
        {
            if (defProp.ValueKind == JsonValueKind.String)
            {
                endpoint = defProp.GetString()?.Trim();
                if (string.IsNullOrEmpty(endpoint))
                {
                    error = "MCP tool definition endpoint must be a non-empty URL.";
                    return false;
                }

                return true;
            }

            if (defProp.ValueKind == JsonValueKind.Object)
            {
                if (!TryGetString(defProp, "endpoint", out var ep)
                    && !TryGetString(defProp, "url", out ep)
                    && !TryGetString(defProp, "body", out ep))
                {
                    error = "MCP tool definition must specify an 'endpoint' URL string.";
                    return false;
                }

                if (!TryGetOptionalInt(defProp, "timeout", 60, out timeout))
                {
                    error = "MCP tool definition timeout must be an integer.";
                    return false;
                }

                endpoint = ep.Trim();
                return true;
            }

            error = "MCP tool definition must be an endpoint URL string or an object containing 'endpoint'.";
            return false;
        }

        if (TryGetString(element, "endpoint", out var directEndpoint) || TryGetString(element, "body", out directEndpoint))
        {
            if (!TryGetOptionalInt(element, "timeout", 60, out timeout))
            {
                error = "MCP tool timeout must be an integer.";
                return false;
            }

            endpoint = directEndpoint.Trim();
            return true;
        }

        error = "MCP tool entry must provide an HTTPS or loopback endpoint in 'definition'.";
        return false;
    }

    private sealed record SkillMarkdownParseResult(
        string Description,
        IReadOnlyList<string> Steps,
        IReadOnlyList<string> Providers,
        string Body,
        string? Error);

    private static SkillMarkdownParseResult ParseSkillMarkdown(string rawText)
    {
        var normalized = NormalizeLineEndings(rawText);
        var lines = normalized.Split('\n');
        var steps = (IReadOnlyList<string>)["*"];
        var providers = (IReadOnlyList<string>)["*"];
        string? frontmatterDescription = null;
        var bodyStartLine = 0;

        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var closing = -1;
            for (var i = 1; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed is "---" or "...")
                {
                    closing = i;
                    break;
                }
            }

            if (closing < 0)
            {
                return new SkillMarkdownParseResult(string.Empty, [], [], string.Empty,
                    "Skill YAML frontmatter is missing a closing '---' line.");
            }

            bodyStartLine = closing + 1;
            var fm = ParseSkillFrontmatter(lines, 1, closing);
            if (fm.Error is not null)
            {
                return new SkillMarkdownParseResult(string.Empty, [], [], string.Empty, fm.Error);
            }

            frontmatterDescription = fm.Description;
            steps = fm.Steps;
            providers = fm.Providers;
        }

        var body = string.Join('\n', lines.Skip(bodyStartLine)).Trim();
        if (string.IsNullOrWhiteSpace(body))
        {
            return new SkillMarkdownParseResult(string.Empty, [], [], string.Empty,
                "Skill markdown body must not be empty.");
        }

        var description = !string.IsNullOrWhiteSpace(frontmatterDescription)
            ? AutomationStore.NormalizeSkillDescription(frontmatterDescription)
            : AutomationStore.ExtractDescription(body);

        return new SkillMarkdownParseResult(description, steps, providers, body, null);
    }

    private sealed record FrontmatterParseResult(
        string? Description,
        IReadOnlyList<string> Steps,
        IReadOnlyList<string> Providers,
        string? Error);

    private static FrontmatterParseResult ParseSkillFrontmatter(string[] lines, int start, int end)
    {
        string? description = null;
        IReadOnlyList<string>? parsedSteps = null;
        IReadOnlyList<string>? parsedProviders = null;

        for (var i = start; i < end; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            if (char.IsWhiteSpace(line[0]))
            {
                return new FrontmatterParseResult(null, [], [], "Unexpected indentation in skill YAML frontmatter.");
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return new FrontmatterParseResult(null, [], [], "Invalid key-value line in skill YAML frontmatter.");
            }

            var key = line[..colon].Trim();
            var valuePart = line[(colon + 1)..].Trim();

            if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                var (scalar, nextIndex) = ReadYamlScalar(lines, i, end, valuePart);
                description = scalar;
                i = nextIndex;
            }
            else if (key.Equals("steps", StringComparison.OrdinalIgnoreCase))
            {
                var (values, nextIndex, err) = ReadYamlStringOrList(lines, i, end, valuePart, "steps");
                if (err is not null)
                {
                    return new FrontmatterParseResult(null, [], [], err);
                }

                i = nextIndex;
                var normalizedSteps = NormalizeSkillSteps(values, out var stepError);
                if (stepError is not null)
                {
                    return new FrontmatterParseResult(null, [], [], stepError);
                }

                parsedSteps = normalizedSteps;
            }
            else if (key.Equals("providers", StringComparison.OrdinalIgnoreCase))
            {
                var (values, nextIndex, err) = ReadYamlStringOrList(lines, i, end, valuePart, "providers");
                if (err is not null)
                {
                    return new FrontmatterParseResult(null, [], [], err);
                }

                i = nextIndex;
                var normalizedProviders = NormalizeSkillProviders(values, out var providerError);
                if (providerError is not null)
                {
                    return new FrontmatterParseResult(null, [], [], providerError);
                }

                parsedProviders = normalizedProviders;
            }
            else if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                // Optional informational name field: skip any indented continuation lines cleanly.
                var (_, nextIndex) = ReadYamlScalar(lines, i, end, valuePart);
                i = nextIndex;
            }
            else
            {
                return new FrontmatterParseResult(null, [], [], $"Unsupported skill frontmatter field '{key}'.");
            }
        }

        return new FrontmatterParseResult(
            description,
            parsedSteps ?? ["*"],
            parsedProviders ?? ["*"],
            null);
    }

    private static (string Value, int LastConsumedLine) ReadYamlScalar(string[] lines, int lineIndex, int end, string raw)
    {
        if (raw is "|" or "|-" or "|+" or ">" or ">-" or ">+" || raw.Length == 0)
        {
            var parts = new List<string>();
            var last = lineIndex;
            for (var j = lineIndex + 1; j < end; j++)
            {
                var next = lines[j];
                if (next.Length == 0)
                {
                    last = j;
                    continue;
                }

                if (!char.IsWhiteSpace(next[0]))
                {
                    break;
                }

                parts.Add(next.Trim());
                last = j;
            }

            return (string.Join(' ', parts), last);
        }

        var continuation = new List<string> { raw };
        var lastLine = lineIndex;
        for (var j = lineIndex + 1; j < end; j++)
        {
            var next = lines[j];
            if (next.Length == 0 || !char.IsWhiteSpace(next[0]))
            {
                break;
            }

            continuation.Add(next.Trim());
            lastLine = j;
        }

        return (UnquoteYaml(string.Join(' ', continuation)), lastLine);
    }

    private static (List<string> Values, int LastConsumedLine, string? Error) ReadYamlStringOrList(
        string[] lines,
        int lineIndex,
        int end,
        string raw,
        string fieldName)
    {
        if (raw.StartsWith('['))
        {
            if (!raw.EndsWith(']'))
            {
                return ([], lineIndex, $"Skill frontmatter '{fieldName}' inline list is missing a closing ']'.");
            }

            var inner = raw[1..^1].Trim();
            if (inner.Length == 0)
            {
                return ([], lineIndex, $"Skill frontmatter '{fieldName}' cannot be empty.");
            }

            var items = inner
                .Split(',')
                .Select(s => UnquoteYaml(s.Trim()))
                .ToList();
            if (items.Any(string.IsNullOrWhiteSpace))
            {
                return ([], lineIndex, $"Skill frontmatter '{fieldName}' contains an empty item.");
            }

            return (items, lineIndex, null);
        }

        if (raw.Length > 0)
        {
            var single = UnquoteYaml(raw);
            return ([single], lineIndex, null);
        }

        var values = new List<string>();
        var last = lineIndex;
        for (var j = lineIndex + 1; j < end; j++)
        {
            var next = lines[j];
            if (string.IsNullOrWhiteSpace(next))
            {
                last = j;
                continue;
            }

            if (!char.IsWhiteSpace(next[0]))
            {
                break;
            }

            var trimmed = next.Trim();
            if (!trimmed.StartsWith('-'))
            {
                return ([], j, $"Skill frontmatter '{fieldName}' list items must start with '- '.");
            }

            var itemValue = UnquoteYaml(trimmed[1..].Trim());
            if (string.IsNullOrWhiteSpace(itemValue))
            {
                return ([], j, $"Skill frontmatter '{fieldName}' contains an empty list item.");
            }

            values.Add(itemValue);
            last = j;
        }

        if (values.Count == 0)
        {
            return ([], last, $"Skill frontmatter '{fieldName}' must be '*' or a non-empty list.");
        }

        return (values, last, null);
    }

    private static IReadOnlyList<string> NormalizeSkillSteps(List<string> rawSteps, out string? error)
    {
        error = null;
        if (rawSteps.Count == 0)
        {
            error = "Skill frontmatter 'steps' must be '*' or a non-empty list of workflow steps.";
            return [];
        }

        var normalized = new List<string>(rawSteps.Count);
        foreach (var raw in rawSteps)
        {
            var trimmed = raw.Trim();
            if (trimmed == "*")
            {
                return ["*"];
            }

            if (!WorkflowStepCatalog.TryParse(trimmed, out var meta))
            {
                error = $"Skill frontmatter references unknown workflow step '{trimmed}'.";
                return [];
            }

            normalized.Add(meta.Name);
        }

        return [.. normalized.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)];
    }

    private static IReadOnlyList<string> NormalizeSkillProviders(List<string> rawProviders, out string? error)
    {
        error = null;
        if (rawProviders.Count == 0)
        {
            error = "Skill frontmatter 'providers' must be '*' or a non-empty list of providers.";
            return [];
        }

        var normalized = new List<string>(rawProviders.Count);
        foreach (var raw in rawProviders)
        {
            var trimmed = raw.Trim();
            if (trimmed == "*")
            {
                return ["*"];
            }

            if (!ProviderWireNames.TryParse(trimmed, out var providerKind))
            {
                error = $"Skill frontmatter references unknown provider '{trimmed}'.";
                return [];
            }

            normalized.Add(ProviderWireNames.ToWireName(providerKind));
        }

        return [.. normalized.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal)];
    }

    internal static string UnquoteYamlValue(string raw) => UnquoteYaml(raw);

    private static string UnquoteYaml(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            var inner = raw[1..^1];
            var sb = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length)
                {
                    var next = inner[++i];
                    sb.Append(next switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => next,
                    });
                }
                else
                {
                    sb.Append(inner[i]);
                }
            }

            return sb.ToString();
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        return raw;
    }

    private static bool TryNormalizeRelativeCwd(string rawCwd, out string normalized)
    {
        normalized = string.Empty;
        if (rawCwd.Contains('\0', StringComparison.Ordinal) || rawCwd.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var value = rawCwd.Trim().Replace('/', '\\').Trim('\\');
        if (value.Length == 0 || value == ".")
        {
            return true;
        }

        if (Path.IsPathRooted(value) || value.Split('\\').Any(p => p == ".."))
        {
            return false;
        }

        normalized = value;
        return true;
    }

    private static bool TryGetString(JsonElement obj, string property, out string value)
    {
        if (obj.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString()!;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetOptionalInt(JsonElement obj, string property, int defaultValue, out int value)
    {
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            value = defaultValue;
            return true;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetOptionalBool(JsonElement obj, string property, bool defaultValue, out bool value)
    {
        if (!obj.TryGetProperty(property, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            value = defaultValue;
            return true;
        }

        if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }

        value = false;
        return false;
    }
}
