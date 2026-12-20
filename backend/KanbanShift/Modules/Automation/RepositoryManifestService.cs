using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.Http;

namespace KanbanShift.Modules.Automation;

internal sealed record ManifestSuggestionItem(
    string Category,
    string Name,
    string SourcePath,
    string SourceHash,
    object? Content,
    object? CurrentContent,
    string Status,
    string? ValidationError);

internal sealed record RepositorySuggestionsResponse(
    string ProjectId,
    string ManifestRoot,
    IReadOnlyList<ManifestSuggestionItem> Skills,
    IReadOnlyList<ManifestSuggestionItem> Hooks,
    IReadOnlyList<ManifestSuggestionItem> Mcp,
    IReadOnlyList<ManifestSuggestionItem> Verification,
    IReadOnlyList<ManifestSuggestionItem> Permissions);

internal sealed record TrustSuggestionRequest(
    string? Category,
    string? Name,
    string? SourceHash);

internal sealed record TrustSuggestionResponse(
    string Category,
    string Name,
    string SourcePath,
    string SourceHash,
    bool Trusted);

internal sealed record ExportAgentConfigRequest(
    bool Overwrite = false,
    bool DryRun = false);

internal sealed record ExportFileDiff(
    string Path,
    string Status,
    string? CurrentContent,
    string ProposedContent);

internal sealed record ExportAgentConfigResponse(
    IReadOnlyList<string> Written,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<ExportFileDiff> Files);

internal sealed record ManifestOperationResult(int StatusCode, object Body);

/// <summary>
/// Coordinates repository manifest suggestion diffing, explicit Trust and enable, and atomic export to
/// <c>&lt;projectRepoRoot&gt;/.kanbanshift/</c> across Automation, Workflow, and Sessions without ever executing
/// untrusted definitions or Git commands (D10, D14, D15, D21, D24, D25, D26).
/// </summary>
internal sealed class RepositoryManifestService(
    IProjectsFacade projects,
    RepositoryManifestReader reader,
    AutomationStore automation,
    IVerificationManifestStore verification,
    IPermissionManifestStore permissions,
    SecretRedactor redactor)
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<RepositorySuggestionsResponse?> GetSuggestionsAsync(string projectId, CancellationToken ct)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false);
        if (project is null)
        {
            return null;
        }

        var repoRoot = project.RepoPath;
        var automationRules = await automation.ListProjectRulesForManifestAsync(projectId, ct).ConfigureAwait(false);
        var verificationRows = await verification.ListForManifestAsync(projectId, ct).ConfigureAwait(false);
        var permissionRows = await permissions.ListProjectRulesForManifestAsync(projectId, ct).ConfigureAwait(false);

        var parsedSkills = await reader.ReadSkillsAsync(repoRoot, ct).ConfigureAwait(false);
        var parsedHooks = await reader.ReadHooksAsync(repoRoot, ct).ConfigureAwait(false);
        var parsedMcp = await reader.ReadMcpAsync(repoRoot, ct).ConfigureAwait(false);
        var parsedVerification = await reader.ReadVerificationAsync(repoRoot, ct).ConfigureAwait(false);
        var parsedPermissions = await reader.ReadPermissionsAsync(repoRoot, ct, projectId).ConfigureAwait(false);

        var skillItems = BuildSkillSuggestions(parsedSkills, automationRules);
        var hookItems = BuildHookSuggestions(parsedHooks, automationRules);
        var mcpItems = BuildMcpSuggestions(parsedMcp, automationRules);
        var verificationItems = BuildVerificationSuggestions(parsedVerification, verificationRows);
        var permissionItems = BuildPermissionSuggestions(parsedPermissions, permissionRows);

        return new RepositorySuggestionsResponse(
            projectId,
            RepositoryManifestReader.ManifestDirName,
            skillItems,
            hookItems,
            mcpItems,
            verificationItems,
            permissionItems);
    }

    public async Task<ManifestOperationResult> TrustSuggestionAsync(string projectId, TrustSuggestionRequest? request, CancellationToken ct)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false);
        if (project is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found", "Project not found.");
        }

        var category = request?.Category?.Trim();
        var name = request?.Name?.Trim();
        var sourceHash = request?.SourceHash?.Trim();
        if (string.IsNullOrEmpty(category) || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(sourceHash))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request", "Provide category, name, and sourceHash.");
        }

        return category switch
        {
            "skills" => await TrustSkillAsync(projectId, project.RepoPath, name, sourceHash, ct).ConfigureAwait(false),
            "hooks" => await TrustHookAsync(projectId, project.RepoPath, name, sourceHash, ct).ConfigureAwait(false),
            "mcp" => await TrustMcpAsync(projectId, project.RepoPath, name, sourceHash, ct).ConfigureAwait(false),
            "verification" => await TrustVerificationAsync(projectId, project.RepoPath, name, sourceHash, ct).ConfigureAwait(false),
            "permissions" => await TrustPermissionAsync(projectId, project.RepoPath, name, sourceHash, ct).ConfigureAwait(false),
            _ => Error(StatusCodes.Status400BadRequest, "invalid_category", "Category must be one of skills, hooks, mcp, verification, or permissions."),
        };
    }

    public async Task<ManifestOperationResult> ExportAsync(string projectId, ExportAgentConfigRequest request, CancellationToken ct)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false);
        if (project is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found", "Project not found.");
        }

        var repoRoot = project.RepoPath;
        var dirCheck = RepositoryManifestReader.InspectManifestDirectory(repoRoot);
        if (dirCheck.Error is not null)
        {
            return Error(StatusCodes.Status400BadRequest, "unsafe_path", dirCheck.Error);
        }

        var automationRules = await automation.ListProjectRulesForManifestAsync(projectId, ct).ConfigureAwait(false);
        var verificationRows = await verification.ListForManifestAsync(projectId, ct).ConfigureAwait(false);
        var permissionRows = await permissions.ListProjectRulesForManifestAsync(projectId, ct).ConfigureAwait(false);

        var activeSkills = automationRules
            .Where(r => r.Rule.Kind == "skill" && r.Active)
            .OrderBy(r => r.Rule.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var activeHooks = automationRules
            .Where(r => r.Rule.Kind == "hook" && r.Active)
            .OrderBy(r => r.Rule.Order)
            .ThenBy(r => r.Rule.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var activeMcp = automationRules
            .Where(r => r.Rule.Kind == "mcp" && r.Active)
            .OrderBy(r => r.Rule.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var approvedVerification = verificationRows
            .Where(v => v.Status == "approved")
            .ToList();
        var activePermissions = permissionRows
            .Where(p => p.Enabled)
            .OrderBy(p => p.Decision)
            .ThenBy(p => p.Kind)
            .ThenBy(p => p.Pattern, StringComparer.Ordinal)
            .ToList();

        if (activeSkills.Count > RepositoryManifestReader.MaxEntries
            || activeHooks.Count > RepositoryManifestReader.MaxEntries
            || activeMcp.Count > RepositoryManifestReader.MaxEntries
            || approvedVerification.Count > RepositoryManifestReader.MaxEntries
            || activePermissions.Count > RepositoryManifestReader.MaxEntries)
        {
            return Error(StatusCodes.Status400BadRequest, "too_many_entries",
                $"Repository manifests support at most {RepositoryManifestReader.MaxEntries} entries per category.");
        }

        if (activeSkills.Count > 0)
        {
            var skillsCheckError = InspectSkillsSubdirectoryForExport(repoRoot);
            if (skillsCheckError is not null)
            {
                return Error(StatusCodes.Status400BadRequest, "unsafe_path", skillsCheckError);
            }
        }

        var proposed = BuildExportFiles(activeSkills, activeHooks, activeMcp, approvedVerification, activePermissions);
        var diffs = new List<ExportFileDiff>(proposed.Count);
        var writeTargets = new List<(ProposedExportFile File, string FullPath, bool NeedsWrite)>(proposed.Count);

        foreach (var proposedFile in proposed)
        {
            var relativePath = proposedFile.RelativePath;
            var proposedContent = proposedFile.Content;
            if (Encoding.UTF8.GetByteCount(proposedContent) > RepositoryManifestReader.MaxFileBytes)
            {
                return Error(StatusCodes.Status400BadRequest, "manifest_too_large",
                    $"Exported file '{relativePath}' exceeds the 64 KiB manifest limit.");
            }

            if (redactor.Redact(proposedContent) != proposedContent)
            {
                return Error(StatusCodes.Status400BadRequest, "secret_detected",
                    $"Refused to export '{relativePath}' because it contains a detected secret or credential pattern.");
            }

            if (!PathContainment.TryResolveInsideRoot(repoRoot, relativePath, out var fullPath, allowRoot: false))
            {
                return Error(StatusCodes.Status400BadRequest, "unsafe_path",
                    $"Refused to write '{relativePath}' because the target path traverses a symbolic link or reparse point.");
            }

            var inspection = await InspectExistingExportTargetAsync(fullPath, ct).ConfigureAwait(false);
            if (inspection.UnsafePathError is not null)
            {
                return Error(StatusCodes.Status400BadRequest, "unsafe_path", inspection.UnsafePathError);
            }

            string status;
            string? currentContent;
            if (!inspection.Exists)
            {
                status = "create";
                currentContent = null;
            }
            else if (inspection.ReadableText is not null
                     && await IsExistingExportSemanticallyEqualAsync(
                         projectId,
                         repoRoot,
                         proposedFile,
                         inspection.ReadableText,
                         activeHooks,
                         activeMcp,
                         approvedVerification,
                         activePermissions,
                         ct).ConfigureAwait(false))
            {
                status = "unchanged";
                currentContent = redactor.Redact(inspection.ReadableText);
            }
            else
            {
                status = "changed";
                currentContent = inspection.ReadableText is null ? null : redactor.Redact(inspection.ReadableText);
            }

            diffs.Add(new ExportFileDiff(relativePath, status, currentContent, proposedContent));
            writeTargets.Add((proposedFile, fullPath, status is "create" or "changed"));
        }

        var conflicts = diffs
            .Where(d => d.Status == "changed")
            .Select(d => d.Path)
            .ToList();

        if (request.DryRun)
        {
            return new ManifestOperationResult(
                StatusCodes.Status200OK,
                new ExportAgentConfigResponse([], conflicts, diffs));
        }

        if (conflicts.Count > 0 && !request.Overwrite)
        {
            return new ManifestOperationResult(
                StatusCodes.Status409Conflict,
                new
                {
                    error = "One or more repository manifest files already exist with different contents. Review the diff and retry with overwrite=true to replace them.",
                    code = "conflicts",
                    conflicts,
                    files = diffs,
                });
        }

        var written = new List<string>();
        foreach (var (proposedFile, fullPath, needsWrite) in writeTargets)
        {
            if (!needsWrite)
            {
                continue;
            }

            var relativePath = proposedFile.RelativePath;
            if (!PathContainment.TryResolveInsideRoot(repoRoot, relativePath, out var verifiedPath, allowRoot: false)
                || !string.Equals(verifiedPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return Error(StatusCodes.Status400BadRequest, "unsafe_path",
                    $"Refused to write '{relativePath}' because the target path changed to an unsafe link.");
            }

            var parentDir = Path.GetDirectoryName(verifiedPath)!;
            var ensureError = EnsureSafeDirectory(repoRoot, parentDir);
            if (ensureError is not null)
            {
                return Error(StatusCodes.Status400BadRequest, "unsafe_path", ensureError);
            }

            var writtenBytes = await WriteAtomicUtf8Async(verifiedPath, proposedFile.Content, ct).ConfigureAwait(false);
            await RepinWrittenManifestHashesAsync(
                projectId,
                repoRoot,
                proposedFile,
                writtenBytes,
                activeHooks,
                activeMcp,
                approvedVerification,
                activePermissions,
                ct).ConfigureAwait(false);
            written.Add(relativePath);
        }

        return new ManifestOperationResult(
            StatusCodes.Status200OK,
            new ExportAgentConfigResponse(written, [], diffs));
    }

    private async Task<ManifestOperationResult> TrustSkillAsync(string projectId, string repoRoot, string name, string sourceHash, CancellationToken ct)
    {
        var parsed = await reader.ReadSkillsAsync(repoRoot, ct).ConfigureAwait(false);
        var match = parsed.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return SourceChangedError();
        }

        if (match.ValidationError is not null || match.Rule is null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", match.ValidationError ?? "Invalid skill manifest.");
        }

        if (!string.Equals(match.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            return SourceChangedError();
        }

        var problem = await automation.TrustRepoRuleAsync(projectId, match.Rule, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", problem);
        }

        return new ManifestOperationResult(
            StatusCodes.Status200OK,
            new TrustSuggestionResponse("skills", match.Name, match.SourcePath, match.SourceHash, true));
    }

    private async Task<ManifestOperationResult> TrustHookAsync(string projectId, string repoRoot, string name, string sourceHash, CancellationToken ct)
    {
        var parsed = await reader.ReadHooksAsync(repoRoot, ct).ConfigureAwait(false);
        var match = parsed.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return SourceChangedError();
        }

        if (match.ValidationError is not null || match.Rule is null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", match.ValidationError ?? "Invalid hook manifest.");
        }

        if (!string.Equals(match.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            return SourceChangedError();
        }

        var problem = await automation.TrustRepoRuleAsync(projectId, match.Rule, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", problem);
        }

        return new ManifestOperationResult(
            StatusCodes.Status200OK,
            new TrustSuggestionResponse("hooks", match.Name, match.SourcePath, match.SourceHash, true));
    }

    private async Task<ManifestOperationResult> TrustMcpAsync(string projectId, string repoRoot, string name, string sourceHash, CancellationToken ct)
    {
        var parsed = await reader.ReadMcpAsync(repoRoot, ct).ConfigureAwait(false);
        var match = parsed.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return SourceChangedError();
        }

        if (match.ValidationError is not null || match.Rule is null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", match.ValidationError ?? "Invalid MCP manifest.");
        }

        if (!string.Equals(match.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            return SourceChangedError();
        }

        var problem = await automation.TrustRepoRuleAsync(projectId, match.Rule, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", problem);
        }

        return new ManifestOperationResult(
            StatusCodes.Status200OK,
            new TrustSuggestionResponse("mcp", match.Name, match.SourcePath, match.SourceHash, true));
    }

    private async Task<ManifestOperationResult> TrustVerificationAsync(string projectId, string repoRoot, string name, string sourceHash, CancellationToken ct)
    {
        var parsed = await reader.ReadVerificationAsync(repoRoot, ct).ConfigureAwait(false);
        var match = parsed.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return SourceChangedError();
        }

        if (match.ValidationError is not null || match.Valid is null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", match.ValidationError ?? "Invalid verification manifest.");
        }

        if (!string.Equals(match.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            return SourceChangedError();
        }

        try
        {
            await verification.TrustRepoCommandAsync(projectId, new TrustRepoVerificationRequest(
                match.Valid.Name,
                match.Valid.Command,
                match.Valid.Cwd,
                match.Valid.TimeoutSeconds,
                match.Valid.Required,
                match.Valid.SourceHash), ct).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            var code = ex.Code switch
            {
                "not_found" => StatusCodes.Status404NotFound,
                "duplicate" => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest,
            };
            return Error(code, ex.Code, ex.Message);
        }

        return new ManifestOperationResult(
            StatusCodes.Status200OK,
            new TrustSuggestionResponse("verification", match.Name, match.SourcePath, match.SourceHash, true));
    }

    private async Task<ManifestOperationResult> TrustPermissionAsync(string projectId, string repoRoot, string name, string sourceHash, CancellationToken ct)
    {
        var parsed = await reader.ReadPermissionsAsync(repoRoot, ct, projectId).ConfigureAwait(false);
        var match = parsed.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return SourceChangedError();
        }

        if (match.ValidationError is not null || match.Valid is null)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_manifest", match.ValidationError ?? "Invalid permission manifest.");
        }

        if (!string.Equals(match.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            return SourceChangedError();
        }

        var kind = match.Valid.Kind == "command" ? PermissionRuleKind.Command : PermissionRuleKind.Tool;
        var decision = match.Valid.Decision == "allow" ? PermissionRuleDecision.Allow : PermissionRuleDecision.Deny;
        try
        {
            await permissions.TrustRepoRuleAsync(projectId, new TrustRepoPermissionRequest(
                kind,
                match.Valid.Pattern,
                decision,
                match.Valid.SourceHash), ct).ConfigureAwait(false);
        }
        catch (SessionException ex)
        {
            return Error(StatusCodes.Status400BadRequest, ex.Code, ex.Message);
        }

        return new ManifestOperationResult(
            StatusCodes.Status200OK,
            new TrustSuggestionResponse("permissions", match.Name, match.SourcePath, match.SourceHash, true));
    }

    private static List<ManifestSuggestionItem> BuildSkillSuggestions(
        List<ParsedSkillSuggestion> parsed,
        List<AutomationStore.ResolvedRule> existingRules)
    {
        var byName = existingRules
            .Where(r => r.Rule.Kind == "skill")
            .ToDictionary(r => r.Rule.Name, StringComparer.OrdinalIgnoreCase);

        var items = new List<ManifestSuggestionItem>(parsed.Count);
        foreach (var entry in parsed)
        {
            if (!byName.TryGetValue(entry.Name, out var existing))
            {
                items.Add(new ManifestSuggestionItem("skills", entry.Name, entry.SourcePath, entry.SourceHash, entry.Content, null, "new", entry.ValidationError));
                continue;
            }

            var currentDesc = AutomationStore.EffectiveSkillDescription(existing.Rule);
            var currentSteps = RepositoryManifestReader.SplitScopeTokens(existing.Rule.Step);
            var currentProviders = RepositoryManifestReader.SplitScopeTokens(existing.Rule.Provider);
            var currentBody = AutomationStore.EffectiveSkillBody(existing.Rule);
            var currentRaw = RepositoryManifestReader.RenderSkillMarkdown(currentDesc, currentSteps, currentProviders, currentBody);
            var currentContent = new SkillSuggestionContent(existing.Rule.Name, currentDesc, currentSteps, currentProviders, currentBody, currentRaw);

            var matching = entry.ValidationError is null
                && entry.Content is not null
                && existing.Active
                && (existing.Rule.SourceHash is null || string.Equals(existing.Rule.SourceHash, entry.SourceHash, StringComparison.Ordinal))
                && string.Equals(currentDesc, entry.Content.Description, StringComparison.Ordinal)
                && currentSteps.SequenceEqual(entry.Content.Steps, StringComparer.Ordinal)
                && currentProviders.SequenceEqual(entry.Content.Providers, StringComparer.Ordinal)
                && string.Equals(currentBody, entry.Content.Body, StringComparison.Ordinal);

            items.Add(new ManifestSuggestionItem(
                "skills",
                entry.Name,
                entry.SourcePath,
                entry.SourceHash,
                entry.Content,
                currentContent,
                matching ? "matching" : "changed",
                entry.ValidationError));
        }

        return items;
    }

    private static List<ManifestSuggestionItem> BuildHookSuggestions(
        List<ParsedHookSuggestion> parsed,
        List<AutomationStore.ResolvedRule> existingRules)
    {
        var byName = existingRules
            .Where(r => r.Rule.Kind == "hook")
            .ToDictionary(r => r.Rule.Name, StringComparer.OrdinalIgnoreCase);

        var items = new List<ManifestSuggestionItem>(parsed.Count);
        foreach (var entry in parsed)
        {
            if (!byName.TryGetValue(entry.Name, out var existing))
            {
                items.Add(new ManifestSuggestionItem("hooks", entry.Name, entry.SourcePath, entry.SourceHash, entry.Content, null, "new", entry.ValidationError));
                continue;
            }

            var r = existing.Rule;
            var currentContent = new HookSuggestionContent(r.Name, r.Event, r.Step, r.Body, false, null, r.Timeout, r.Order, r.Blocking, r.RepoRoot);
            var matching = entry.ValidationError is null
                && entry.Content is not null
                && existing.Active
                && (r.SourceHash is null || string.Equals(r.SourceHash, entry.SourceHash, StringComparison.Ordinal))
                && string.Equals(r.Event, entry.Content.Event, StringComparison.Ordinal)
                && string.Equals(r.Step, entry.Content.Step, StringComparison.Ordinal)
                && string.Equals(r.Body, entry.Content.Command, StringComparison.Ordinal)
                && r.Timeout == entry.Content.Timeout
                && r.Order == entry.Content.Order
                && r.Blocking == entry.Content.Blocking
                && r.RepoRoot == entry.Content.RepoRoot;

            items.Add(new ManifestSuggestionItem(
                "hooks",
                entry.Name,
                entry.SourcePath,
                entry.SourceHash,
                entry.Content,
                currentContent,
                matching ? "matching" : "changed",
                entry.ValidationError));
        }

        return items;
    }

    private static List<ManifestSuggestionItem> BuildMcpSuggestions(
        List<ParsedMcpSuggestion> parsed,
        List<AutomationStore.ResolvedRule> existingRules)
    {
        var byName = existingRules
            .Where(r => r.Rule.Kind == "mcp")
            .ToDictionary(r => r.Rule.Name, StringComparer.OrdinalIgnoreCase);

        var items = new List<ManifestSuggestionItem>(parsed.Count);
        foreach (var entry in parsed)
        {
            if (!byName.TryGetValue(entry.Name, out var existing))
            {
                items.Add(new ManifestSuggestionItem("mcp", entry.Name, entry.SourcePath, entry.SourceHash, entry.Content, null, "new", entry.ValidationError));
                continue;
            }

            var r = existing.Rule;
            var currentContent = new McpSuggestionContent(r.Name, r.Description, new McpToolDefinitionContent(r.Body, r.Timeout));
            var matching = entry.ValidationError is null
                && entry.Content is not null
                && existing.Active
                && (r.SourceHash is null || string.Equals(r.SourceHash, entry.SourceHash, StringComparison.Ordinal))
                && string.Equals(r.Body, entry.Content.Definition.Endpoint, StringComparison.Ordinal)
                && r.Timeout == entry.Content.Definition.Timeout
                && string.Equals(r.Description ?? string.Empty, entry.Content.Description ?? string.Empty, StringComparison.Ordinal);

            items.Add(new ManifestSuggestionItem(
                "mcp",
                entry.Name,
                entry.SourcePath,
                entry.SourceHash,
                entry.Content,
                currentContent,
                matching ? "matching" : "changed",
                entry.ValidationError));
        }

        return items;
    }

    private static List<ManifestSuggestionItem> BuildVerificationSuggestions(
        List<ParsedVerificationSuggestion> parsed,
        IReadOnlyList<VerificationManifestCommand> existingCommands)
    {
        var items = new List<ManifestSuggestionItem>(parsed.Count);
        foreach (var entry in parsed)
        {
            var existing = existingCommands.FirstOrDefault(c => string.Equals(c.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is null && entry.Content is not null)
            {
                existing = existingCommands.FirstOrDefault(c =>
                    string.Equals(c.Command, entry.Content.Command, StringComparison.Ordinal)
                    && string.Equals(c.Cwd, entry.Content.Cwd, StringComparison.Ordinal));
            }

            if (existing is null)
            {
                items.Add(new ManifestSuggestionItem("verification", entry.Name, entry.SourcePath, entry.SourceHash, entry.Content, null, "new", entry.ValidationError));
                continue;
            }

            var currentContent = new VerificationSuggestionContent(existing.Name, existing.Command, existing.Cwd, existing.TimeoutSeconds, existing.Required);
            var matching = entry.ValidationError is null
                && entry.Content is not null
                && string.Equals(existing.Status, "approved", StringComparison.Ordinal)
                && (existing.SourceHash is null || string.Equals(existing.SourceHash, entry.SourceHash, StringComparison.Ordinal))
                && string.Equals(existing.Name, entry.Content.Name, StringComparison.Ordinal)
                && string.Equals(existing.Command, entry.Content.Command, StringComparison.Ordinal)
                && string.Equals(existing.Cwd, entry.Content.Cwd, StringComparison.Ordinal)
                && existing.TimeoutSeconds == entry.Content.TimeoutSeconds
                && existing.Required == entry.Content.Required;

            items.Add(new ManifestSuggestionItem(
                "verification",
                entry.Name,
                entry.SourcePath,
                entry.SourceHash,
                entry.Content,
                currentContent,
                matching ? "matching" : "changed",
                entry.ValidationError));
        }

        return items;
    }

    private static List<ManifestSuggestionItem> BuildPermissionSuggestions(
        List<ParsedPermissionSuggestion> parsed,
        IReadOnlyList<PermissionManifestRule> existingRules)
    {
        var items = new List<ManifestSuggestionItem>(parsed.Count);
        foreach (var entry in parsed)
        {
            PermissionManifestRule? existing = null;
            if (entry.Content is not null)
            {
                var targetKind = entry.Content.Kind == "command" ? PermissionRuleKind.Command : PermissionRuleKind.Tool;
                var targetDecision = entry.Content.Decision == "allow" ? PermissionRuleDecision.Allow : PermissionRuleDecision.Deny;
                existing = existingRules.FirstOrDefault(r =>
                    r.Kind == targetKind
                    && r.Decision == targetDecision
                    && string.Equals(r.Pattern, entry.Content.Pattern, StringComparison.Ordinal));

                if (existing is null)
                {
                    existing = existingRules
                        .Where(r => r.Kind == targetKind && string.Equals(r.Pattern, entry.Content.Pattern, StringComparison.Ordinal))
                        .OrderByDescending(r => r.Enabled)
                        .FirstOrDefault();
                }
            }

            if (existing is null)
            {
                items.Add(new ManifestSuggestionItem("permissions", entry.Name, entry.SourcePath, entry.SourceHash, entry.Content, null, "new", entry.ValidationError));
                continue;
            }

            var existingDecision = existing.Decision == PermissionRuleDecision.Allow ? "allow" : "deny";
            var existingKind = existing.Kind == PermissionRuleKind.Command ? "command" : "tool";
            var currentContent = new PermissionSuggestionContent(existingDecision, existingKind, existing.Pattern);

            var matching = entry.ValidationError is null
                && entry.Content is not null
                && existing.Enabled
                && (existing.SourceHash is null || string.Equals(existing.SourceHash, entry.SourceHash, StringComparison.Ordinal))
                && string.Equals(existingDecision, entry.Content.Decision, StringComparison.Ordinal)
                && string.Equals(existingKind, entry.Content.Kind, StringComparison.Ordinal)
                && string.Equals(existing.Pattern, entry.Content.Pattern, StringComparison.Ordinal);

            items.Add(new ManifestSuggestionItem(
                "permissions",
                entry.Name,
                entry.SourcePath,
                entry.SourceHash,
                entry.Content,
                currentContent,
                matching ? "matching" : "changed",
                entry.ValidationError));
        }

        return items;
    }

    private sealed record ProposedExportFile(
        string RelativePath,
        string Category,
        string Content,
        AutomationStore.ResolvedRule? SkillRule = null);

    private static List<ProposedExportFile> BuildExportFiles(
        List<AutomationStore.ResolvedRule> skills,
        List<AutomationStore.ResolvedRule> hooks,
        List<AutomationStore.ResolvedRule> mcpTools,
        List<VerificationManifestCommand> verificationCommands,
        List<PermissionManifestRule> permissionRules)
    {
        var files = new List<ProposedExportFile>();

        foreach (var skill in skills)
        {
            var description = AutomationStore.EffectiveSkillDescription(skill.Rule);
            var steps = RepositoryManifestReader.SplitScopeTokens(skill.Rule.Step);
            var providers = RepositoryManifestReader.SplitScopeTokens(skill.Rule.Provider);
            var instructions = AutomationStore.EffectiveSkillBody(skill.Rule);
            var markdown = RepositoryManifestReader.RenderSkillMarkdown(description, steps, providers, instructions);
            files.Add(new ProposedExportFile($".kanbanshift/skills/{skill.Rule.Name}.md", "skills", markdown, skill));
        }

        if (hooks.Count > 0)
        {
            var hookEntries = hooks.Select(h => new
            {
                name = h.Rule.Name,
                @event = h.Rule.Event,
                step = h.Rule.Step,
                command = h.Rule.Body,
                timeout = h.Rule.Timeout,
                order = h.Rule.Order,
                blocking = h.Rule.Blocking,
                repoRoot = h.Rule.RepoRoot,
            }).ToList();
            files.Add(new ProposedExportFile(".kanbanshift/hooks.json", "hooks", JsonSerializer.Serialize(hookEntries, PrettyJson) + "\n"));
        }

        if (verificationCommands.Count > 0)
        {
            var commandEntries = verificationCommands.Select(v => new
            {
                name = v.Name,
                command = v.Command,
                cwd = string.IsNullOrEmpty(v.Cwd) ? null : v.Cwd.Replace('\\', '/'),
                timeoutSeconds = v.TimeoutSeconds,
                required = v.Required,
            }).ToList();
            files.Add(new ProposedExportFile(".kanbanshift/verification.json", "verification", JsonSerializer.Serialize(new
            {
                commands = commandEntries,
            }, PrettyJson) + "\n"));
        }

        if (permissionRules.Count > 0)
        {
            var ruleEntries = permissionRules.Select(p => new
            {
                decision = p.Decision == PermissionRuleDecision.Allow ? "allow" : "deny",
                kind = p.Kind == PermissionRuleKind.Command ? "command" : "tool",
                pattern = p.Pattern,
            }).ToList();
            files.Add(new ProposedExportFile(".kanbanshift/permissions.json", "permissions", JsonSerializer.Serialize(new
            {
                rules = ruleEntries,
            }, PrettyJson) + "\n"));
        }

        if (mcpTools.Count > 0)
        {
            var toolEntries = mcpTools.Select(m => new
            {
                name = m.Rule.Name,
                description = string.IsNullOrWhiteSpace(m.Rule.Description) ? null : m.Rule.Description,
                definition = new
                {
                    endpoint = m.Rule.Body,
                    timeout = m.Rule.Timeout,
                },
            }).ToList();
            files.Add(new ProposedExportFile(".kanbanshift/mcp.json", "mcp", JsonSerializer.Serialize(new
            {
                tools = toolEntries,
            }, PrettyJson) + "\n"));
        }

        return [.. files.OrderBy(f => f.RelativePath, StringComparer.Ordinal)];
    }

    private async Task<bool> IsExistingExportSemanticallyEqualAsync(
        string projectId,
        string repoRoot,
        ProposedExportFile proposed,
        string existingText,
        List<AutomationStore.ResolvedRule> activeHooks,
        List<AutomationStore.ResolvedRule> activeMcp,
        List<VerificationManifestCommand> approvedVerification,
        List<PermissionManifestRule> activePermissions,
        CancellationToken ct)
    {
        if (string.Equals(
                RepositoryManifestReader.NormalizeLineEndings(existingText),
                RepositoryManifestReader.NormalizeLineEndings(proposed.Content),
                StringComparison.Ordinal))
        {
            return true;
        }

        if (redactor.Redact(existingText) != existingText)
        {
            return false;
        }

        switch (proposed.Category)
        {
            case "skills" when proposed.SkillRule is { } skill:
                {
                    if (!RepositoryManifestReader.TryParseSkillForComparison(
                            existingText,
                            out var diskDesc,
                            out var diskSteps,
                            out var diskProviders,
                            out var diskBody))
                    {
                        return false;
                    }

                    var expectedDesc = AutomationStore.EffectiveSkillDescription(skill.Rule);
                    var expectedSteps = RepositoryManifestReader.SplitScopeTokens(skill.Rule.Step);
                    var expectedProviders = RepositoryManifestReader.SplitScopeTokens(skill.Rule.Provider);
                    var expectedBody = AutomationStore.EffectiveSkillBody(skill.Rule);
                    return string.Equals(diskDesc, expectedDesc, StringComparison.Ordinal)
                        && diskSteps.SequenceEqual(expectedSteps, StringComparer.Ordinal)
                        && diskProviders.SequenceEqual(expectedProviders, StringComparer.Ordinal)
                        && string.Equals(diskBody, expectedBody, StringComparison.Ordinal);
                }
            case "hooks":
                {
                    var parsed = await reader.ReadHooksAsync(repoRoot, ct).ConfigureAwait(false);
                    if (parsed.Count != activeHooks.Count || parsed.Any(h => h.ValidationError is not null || h.Content is null))
                    {
                        return false;
                    }

                    var orderedDisk = parsed
                        .OrderBy(h => h.Content!.Order)
                        .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    for (var i = 0; i < activeHooks.Count; i++)
                    {
                        var disk = orderedDisk[i].Content!;
                        var active = activeHooks[i].Rule;
                        if (!string.Equals(disk.Name, active.Name, StringComparison.Ordinal)
                            || !string.Equals(disk.Event, active.Event, StringComparison.Ordinal)
                            || !string.Equals(disk.Step, active.Step, StringComparison.Ordinal)
                            || !string.Equals(disk.Command, active.Body, StringComparison.Ordinal)
                            || disk.Timeout != active.Timeout
                            || disk.Order != active.Order
                            || disk.Blocking != active.Blocking
                            || disk.RepoRoot != active.RepoRoot)
                        {
                            return false;
                        }
                    }

                    return true;
                }
            case "verification":
                {
                    var parsed = await reader.ReadVerificationAsync(repoRoot, ct).ConfigureAwait(false);
                    if (parsed.Count != approvedVerification.Count || parsed.Any(v => v.ValidationError is not null || v.Content is null))
                    {
                        return false;
                    }

                    for (var i = 0; i < approvedVerification.Count; i++)
                    {
                        var disk = parsed[i].Content!;
                        var active = approvedVerification[i];
                        if (!string.Equals(disk.Name, active.Name, StringComparison.Ordinal)
                            || !string.Equals(disk.Command, active.Command, StringComparison.Ordinal)
                            || !string.Equals(disk.Cwd, active.Cwd, StringComparison.Ordinal)
                            || disk.TimeoutSeconds != active.TimeoutSeconds
                            || disk.Required != active.Required)
                        {
                            return false;
                        }
                    }

                    return true;
                }
            case "permissions":
                {
                    var parsed = await reader.ReadPermissionsAsync(repoRoot, ct, projectId).ConfigureAwait(false);
                    if (parsed.Count != activePermissions.Count || parsed.Any(p => p.ValidationError is not null || p.Content is null))
                    {
                        return false;
                    }

                    var orderedDisk = parsed
                        .Select(p => p.Content!)
                        .OrderBy(p => p.Decision, StringComparer.Ordinal)
                        .ThenBy(p => p.Kind, StringComparer.Ordinal)
                        .ThenBy(p => p.Pattern, StringComparer.Ordinal)
                        .ToList();
                    var orderedActive = activePermissions
                        .Select(p => new PermissionSuggestionContent(
                            p.Decision == PermissionRuleDecision.Allow ? "allow" : "deny",
                            p.Kind == PermissionRuleKind.Command ? "command" : "tool",
                            p.Pattern))
                        .OrderBy(p => p.Decision, StringComparer.Ordinal)
                        .ThenBy(p => p.Kind, StringComparer.Ordinal)
                        .ThenBy(p => p.Pattern, StringComparer.Ordinal)
                        .ToList();
                    return orderedDisk.SequenceEqual(orderedActive);
                }
            case "mcp":
                {
                    var parsed = await reader.ReadMcpAsync(repoRoot, ct).ConfigureAwait(false);
                    if (parsed.Count != activeMcp.Count || parsed.Any(m => m.ValidationError is not null || m.Content is null))
                    {
                        return false;
                    }

                    var orderedDisk = parsed
                        .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    for (var i = 0; i < activeMcp.Count; i++)
                    {
                        var disk = orderedDisk[i].Content!;
                        var active = activeMcp[i].Rule;
                        var activeDesc = string.IsNullOrWhiteSpace(active.Description) ? string.Empty : active.Description.Trim();
                        if (!string.Equals(disk.Name, active.Name, StringComparison.Ordinal)
                            || !string.Equals(disk.Description ?? string.Empty, activeDesc, StringComparison.Ordinal)
                            || !string.Equals(disk.Definition.Endpoint, active.Body, StringComparison.Ordinal)
                            || disk.Definition.Timeout != active.Timeout)
                        {
                            return false;
                        }
                    }

                    return true;
                }
            default:
                return false;
        }
    }

    private async Task RepinWrittenManifestHashesAsync(
        string projectId,
        string repoRoot,
        ProposedExportFile writtenFile,
        byte[] writtenBytes,
        List<AutomationStore.ResolvedRule> activeHooks,
        List<AutomationStore.ResolvedRule> activeMcp,
        List<VerificationManifestCommand> approvedVerification,
        List<PermissionManifestRule> activePermissions,
        CancellationToken ct)
    {
        switch (writtenFile.Category)
        {
            case "skills" when writtenFile.SkillRule is { Rule.SourceHash: not null } skill:
                {
                    var exactHash = RepositoryManifestReader.DigestBytes(writtenBytes);
                    await automation.RepinExportedRuleHashAsync(projectId, skill.Id, exactHash, ct).ConfigureAwait(false);
                    break;
                }
            case "hooks":
                {
                    var repoHooks = activeHooks.Where(h => h.Rule.SourceHash is not null).ToList();
                    if (repoHooks.Count == 0)
                    {
                        break;
                    }

                    var parsed = await reader.ReadHooksAsync(repoRoot, ct).ConfigureAwait(false);
                    foreach (var hook in repoHooks)
                    {
                        var match = parsed.FirstOrDefault(p =>
                            p.ValidationError is null
                            && p.Rule is not null
                            && string.Equals(p.Name, hook.Rule.Name, StringComparison.OrdinalIgnoreCase));
                        if (match is not null)
                        {
                            await automation.RepinExportedRuleHashAsync(projectId, hook.Id, match.SourceHash, ct).ConfigureAwait(false);
                        }
                    }

                    break;
                }
            case "mcp":
                {
                    var repoMcp = activeMcp.Where(m => m.Rule.SourceHash is not null).ToList();
                    if (repoMcp.Count == 0)
                    {
                        break;
                    }

                    var parsed = await reader.ReadMcpAsync(repoRoot, ct).ConfigureAwait(false);
                    foreach (var mcp in repoMcp)
                    {
                        var match = parsed.FirstOrDefault(p =>
                            p.ValidationError is null
                            && p.Rule is not null
                            && string.Equals(p.Name, mcp.Rule.Name, StringComparison.OrdinalIgnoreCase));
                        if (match is not null)
                        {
                            await automation.RepinExportedRuleHashAsync(projectId, mcp.Id, match.SourceHash, ct).ConfigureAwait(false);
                        }
                    }

                    break;
                }
            case "verification":
                {
                    var repoCommands = approvedVerification.Where(v => v.SourceHash is not null).ToList();
                    if (repoCommands.Count == 0)
                    {
                        break;
                    }

                    var parsed = await reader.ReadVerificationAsync(repoRoot, ct).ConfigureAwait(false);
                    foreach (var command in repoCommands)
                    {
                        var match = parsed.FirstOrDefault(p =>
                            p.ValidationError is null
                            && p.Valid is not null
                            && string.Equals(p.Valid.Name, command.Name, StringComparison.Ordinal));
                        if (match is not null)
                        {
                            await verification.RepinRepoCommandHashAsync(projectId, command.Id, match.SourceHash, ct).ConfigureAwait(false);
                        }
                    }

                    break;
                }
            case "permissions":
                {
                    var repoRules = activePermissions.Where(p => p.SourceHash is not null).ToList();
                    if (repoRules.Count == 0)
                    {
                        break;
                    }

                    var parsed = await reader.ReadPermissionsAsync(repoRoot, ct, projectId).ConfigureAwait(false);
                    foreach (var rule in repoRules)
                    {
                        var decision = rule.Decision == PermissionRuleDecision.Allow ? "allow" : "deny";
                        var kind = rule.Kind == PermissionRuleKind.Command ? "command" : "tool";
                        var match = parsed.FirstOrDefault(p =>
                            p.ValidationError is null
                            && p.Valid is not null
                            && string.Equals(p.Valid.Decision, decision, StringComparison.Ordinal)
                            && string.Equals(p.Valid.Kind, kind, StringComparison.Ordinal)
                            && string.Equals(p.Valid.Pattern, rule.Pattern, StringComparison.Ordinal));
                        if (match is not null)
                        {
                            await permissions.RepinRepoRuleHashAsync(projectId, rule.Id, match.SourceHash, ct).ConfigureAwait(false);
                        }
                    }

                    break;
                }
        }
    }

    private static string? InspectSkillsSubdirectoryForExport(string repoRoot)
    {
        var candidate = Path.Combine(repoRoot, RepositoryManifestReader.ManifestDirName, RepositoryManifestReader.SkillsDirName);
        if (!Path.Exists(candidate))
        {
            return null;
        }

        if (!PathContainment.TryResolveInsideRoot(repoRoot, ".kanbanshift/skills", out var fullPath, allowRoot: false))
        {
            return ".kanbanshift/skills cannot be a symbolic link or reparse point.";
        }

        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return ".kanbanshift/skills cannot be a symbolic link or reparse point.";
            }

            if ((attrs & FileAttributes.Directory) == 0)
            {
                return ".kanbanshift/skills must be an ordinary directory, not a file.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Could not inspect .kanbanshift/skills directory.";
        }

        return null;
    }

    private sealed record ExistingTargetInspection(bool Exists, string? ReadableText, string? UnsafePathError);

    private static async Task<ExistingTargetInspection> InspectExistingExportTargetAsync(string fullPath, CancellationToken ct)
    {
        if (!Path.Exists(fullPath))
        {
            return new ExistingTargetInspection(false, null, null);
        }

        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return new ExistingTargetInspection(true, null, "Refused to overwrite a symbolic link or reparse point.");
            }

            if ((attrs & FileAttributes.Directory) != 0)
            {
                return new ExistingTargetInspection(true, null, "Target manifest path is a directory, not a file.");
            }

            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan | FileOptions.Asynchronous);
            if (stream.Length > RepositoryManifestReader.MaxFileBytes)
            {
                return new ExistingTargetInspection(true, null, null);
            }

            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            try
            {
                var text = Utf8NoBom.GetString(bytes);
                return text.Contains('\0', StringComparison.Ordinal)
                    ? new ExistingTargetInspection(true, null, null)
                    : new ExistingTargetInspection(true, text, null);
            }
            catch (DecoderFallbackException)
            {
                return new ExistingTargetInspection(true, null, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ExistingTargetInspection(true, null, "Could not inspect existing manifest file safely.");
        }
    }

    private static string? EnsureSafeDirectory(string repoRoot, string targetDir)
    {
        var relative = Path.GetRelativePath(repoRoot, targetDir);
        if (!PathContainment.TryResolveInsideRoot(repoRoot, relative, out var safeDir, allowRoot: false))
        {
            return "Target directory escapes the repository root or traverses a reparse point.";
        }

        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            if (Path.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    return "Refused to write through a symbolic link or reparse point.";
                }

                if ((attrs & FileAttributes.Directory) == 0)
                {
                    return "Target directory path is blocked by an existing file.";
                }
            }
            else
            {
                Directory.CreateDirectory(current);
            }
        }

        return string.Equals(current, safeDir, StringComparison.OrdinalIgnoreCase)
            ? null
            : "Target directory resolution mismatch.";
    }

    private static async Task<byte[]> WriteAtomicUtf8Async(string targetPath, string content, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var tempPath = Path.Combine(directory, $".kanbanshift-export-{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = Utf8NoBom.GetBytes(content);
            await File.WriteAllBytesAsync(tempPath, bytes, ct).ConfigureAwait(false);
            File.Move(tempPath, targetPath, overwrite: true);
            return bytes;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of staging file.
            }

            throw;
        }
    }

    private static ManifestOperationResult SourceChangedError() =>
        Error(StatusCodes.Status409Conflict, "source_changed",
            "The repository manifest changed or was removed while you were reviewing it. Refresh and review the latest version before trusting.");

    private static ManifestOperationResult Error(int statusCode, string code, string message) =>
        new(statusCode, new
        {
            error = message,
            code,
        });
}
