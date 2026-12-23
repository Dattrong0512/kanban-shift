using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// Store for per-project provider default approval levels (<c>project_provider_approvals</c>) and the level chosen for a ticket
/// (<c>ticket_approval_modes</c>), both owned by Sessions.
/// Enforces live provider capabilities (only offering levels the CLI can enforce) and per-project Full access confirmation.
/// </summary>
internal sealed class ApprovalPreferences(SqliteDatabase db, OutboxSignal outbox, IAgentLauncher launcher, TimeProvider time) : IApprovalPreferences
{
    private static readonly ProviderKind[] TrackedProviders =
    [
        ProviderKind.ClaudeCode,
        ProviderKind.Codex,
        ProviderKind.GeminiCli,
    ];

    private sealed record Row(string Provider_Kind, string Approval_Mode, long? Full_Access_Confirmed_At, long Updated_At);

    public async Task<ProjectApprovalModesDto> ListAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = (await c.QueryAsync<Row>(new CommandDefinition(
            """
            SELECT provider_kind, approval_mode, full_access_confirmed_at, updated_at
            FROM project_provider_approvals
            WHERE project_id = @projectId
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false))
            .ToDictionary(r => r.Provider_Kind, StringComparer.OrdinalIgnoreCase);

        long? confirmedAt = rows.Values
            .Where(r => r.Full_Access_Confirmed_At.HasValue)
            .Select(r => r.Full_Access_Confirmed_At)
            .Min();

        var items = new List<ProviderApprovalDefaultDto>(TrackedProviders.Length);
        foreach (var provider in TrackedProviders)
        {
            var supported = SupportedModesOf(provider);
            var key = ProviderDb(provider);
            if (rows.TryGetValue(key, out var row))
            {
                var parsed = ModeOf(row.Approval_Mode);
                var effective = supported.Contains(parsed) ? parsed : DefaultModeFor(supported);
                items.Add(new ProviderApprovalDefaultDto(provider, effective, supported, row.Updated_At));
            }
            else
            {
                items.Add(new ProviderApprovalDefaultDto(provider, DefaultModeFor(supported), supported, null));
            }
        }

        return new ProjectApprovalModesDto(projectId, confirmedAt.HasValue, confirmedAt, items);
    }

    public async Task<ApprovalMode> GetDefaultAsync(string projectId, ProviderKind provider, CancellationToken ct = default)
    {
        var supported = SupportedModesOf(provider);
        if (supported.Count == 1 && supported[0] == ApprovalMode.ReadOnly)
        {
            return ApprovalMode.ReadOnly;
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var stored = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            """
            SELECT approval_mode FROM project_provider_approvals
            WHERE project_id = @projectId AND provider_kind = @provider
            """, new
            {
                projectId,
                provider = ProviderDb(provider),
            }, cancellationToken: ct)).ConfigureAwait(false);

        if (stored is null)
        {
            return DefaultModeFor(supported);
        }

        var parsed = ModeOf(stored);
        return supported.Contains(parsed) ? parsed : DefaultModeFor(supported);
    }

    public async Task<ApprovalMode?> FindForTicketAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var stored = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT approval_mode FROM ticket_approval_modes WHERE ticket_id = @ticketId", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return stored is null ? null : ModeOf(stored);
    }

    public async Task<ApprovalMode> GetForTicketAsync(string ticketId, string projectId, ProviderKind provider, CancellationToken ct = default) =>
        await FindForTicketAsync(ticketId, ct).ConfigureAwait(false) is { } chosen && SupportedModesOf(provider).Contains(chosen)
            ? chosen
            : await GetDefaultAsync(projectId, provider, ct).ConfigureAwait(false);

    public async Task SetForTicketAsync(string ticketId, string projectId, ProviderKind provider, ApprovalMode mode, bool confirmFullAccess,
        CancellationToken ct = default)
    {
        ValidateProvider(provider);
        var supported = SupportedModesOf(provider);
        if (mode == ApprovalMode.ReadOnly || !supported.Contains(mode))
        {
            throw new SessionException("unsupported_approval_mode",
                $"{DisplayName(provider)} does not support '{ModeDb(mode)}'. Supported levels: {string.Join(", ", supported.Select(ModeDb))}.");
        }

        if (mode == ApprovalMode.FullAccess && !await IsFullAccessConfirmedAsync(projectId, ct).ConfigureAwait(false))
        {
            if (!confirmFullAccess)
            {
                throw new SessionException("full_access_confirmation_required",
                    "Confirm the Full access risk dialog before enabling it for this project.");
            }

            await ConfirmFullAccessAsync(projectId, provider, ct).ConfigureAwait(false);
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ticket_approval_modes(ticket_id, approval_mode, updated_at) VALUES (@ticketId, @mode, @now)
            ON CONFLICT(ticket_id) DO UPDATE SET approval_mode = excluded.approval_mode, updated_at = excluded.updated_at
            """, new
            {
                ticketId,
                mode = ModeDb(mode),
                now = time.GetUtcNow().ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    public async Task<bool> IsFullAccessConfirmedAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS(
                SELECT 1 FROM project_provider_approvals
                WHERE project_id = @projectId AND full_access_confirmed_at IS NOT NULL
            )
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task ConfirmFullAccessAsync(string projectId, ProviderKind provider, CancellationToken ct = default)
    {
        ValidateProvider(provider);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var defaultMode = ModeDb(DefaultModeFor(SupportedModesOf(provider)));
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO project_provider_approvals(project_id, provider_kind, approval_mode, full_access_confirmed_at, updated_at)
            VALUES (@projectId, @provider, @defaultMode, @now, @now)
            ON CONFLICT(project_id, provider_kind) DO UPDATE SET
                full_access_confirmed_at = COALESCE(full_access_confirmed_at, excluded.full_access_confirmed_at),
                updated_at = excluded.updated_at
            """, new
            {
                projectId,
                provider = ProviderDb(provider),
                defaultMode,
                now,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    public async Task<ProjectApprovalModesDto> SetAsync(string projectId, ProviderKind provider, ApprovalMode mode, bool confirmFullAccess = false,
        CancellationToken ct = default)
    {
        ValidateProvider(provider);
        var supported = SupportedModesOf(provider);
        if (!supported.Contains(mode))
        {
            throw new SessionException("unsupported_approval_mode",
                $"{DisplayName(provider)} does not support '{ModeDb(mode)}'. Supported levels: {string.Join(", ", supported.Select(ModeDb))}.");
        }

        var alreadyConfirmed = await IsFullAccessConfirmedAsync(projectId, ct).ConfigureAwait(false);
        if (mode == ApprovalMode.FullAccess && !alreadyConfirmed && !confirmFullAccess)
        {
            throw new SessionException("full_access_confirmation_required",
                "Confirm the Full access risk dialog before enabling it for this project.");
        }

        var now = time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var recordConfirmation = mode == ApprovalMode.FullAccess && (confirmFullAccess || alreadyConfirmed);
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO project_provider_approvals(project_id, provider_kind, approval_mode, full_access_confirmed_at, updated_at)
                VALUES (@projectId, @provider, @mode, @confirmedAt, @now)
                ON CONFLICT(project_id, provider_kind) DO UPDATE SET
                    approval_mode = excluded.approval_mode,
                    full_access_confirmed_at = COALESCE(full_access_confirmed_at, excluded.full_access_confirmed_at),
                    updated_at = excluded.updated_at
                """, new
                {
                    projectId,
                    provider = ProviderDb(provider),
                    mode = ModeDb(mode),
                    confirmedAt = recordConfirmation ? nowMs : (long?)null,
                    now = nowMs,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(SessionEventTypes.ApprovalModesChanged, new
            {
                projectId,
                provider = ProviderDb(provider),
                approvalMode = ModeDb(mode),
            }, projectId, at: now), ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        outbox.Notify();
        return await ListAsync(projectId, ct).ConfigureAwait(false);
    }

    public IReadOnlyList<ApprovalMode> SupportedModesOf(ProviderKind provider) => provider switch
    {
        ProviderKind.ClaudeCode or ProviderKind.Codex or ProviderKind.GeminiCli => launcher.CapabilitiesOf(provider).SupportedApprovalModes,
        _ => AgentCapabilities.ReadOnlyApprovalModes,
    };

    public static bool TryParseProvider(string value, out ProviderKind kind) => ProviderWireNames.TryParse(value, out kind);

    internal static ApprovalMode DefaultModeFor(IReadOnlyList<ApprovalMode> supported) =>
        supported.Contains(ApprovalMode.Ask) ? ApprovalMode.Ask : ApprovalMode.ReadOnly;

    internal static string ModeDb(ApprovalMode mode) => mode switch
    {
        ApprovalMode.AutoEdits => "autoEdits",
        ApprovalMode.FullAccess => "fullAccess",
        ApprovalMode.ReadOnly => "readOnly",
        _ => "ask",
    };

    internal static ApprovalMode ModeOf(string? value) => value switch
    {
        "autoEdits" => ApprovalMode.AutoEdits,
        "fullAccess" => ApprovalMode.FullAccess,
        "readOnly" => ApprovalMode.ReadOnly,
        _ => ApprovalMode.Ask,
    };

    internal static string ProviderDb(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "claudeCode",
        ProviderKind.Codex => "codex",
        ProviderKind.GeminiCli => "geminiCli",
        _ => throw new SessionException("invalid_provider", "Unsupported provider for approval modes."),
    };

    private static void ValidateProvider(ProviderKind kind)
    {
        if (kind is not (ProviderKind.ClaudeCode or ProviderKind.Codex or ProviderKind.GeminiCli))
        {
            throw new SessionException("invalid_provider", "Unsupported provider for approval modes.");
        }
    }

    private static string DisplayName(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "Claude Code",
        ProviderKind.Codex => "Codex",
        ProviderKind.GeminiCli => "Gemini CLI",
        _ => kind.ToString(),
    };
}
