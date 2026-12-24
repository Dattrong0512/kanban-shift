using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Usage.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Usage;

/// <summary>Splits the turns of a period by workflow step, by ticket, and into first runs and rework.</summary>
internal sealed partial class UsageService
{
    /// <summary>A turn with the step run it belongs to, or null when no run matches.</summary>
    private sealed record AttributedTurn(UsageTurnRow Row, StepRunSpan? Run)
    {
        /// <summary>The matched run is exact; without one, the step recorded with the turn still names the step.</summary>
        public string? Step => Run?.Step ?? (string.IsNullOrWhiteSpace(Row.Workflow_Step) ? null : Row.Workflow_Step);

        public string? TicketRef => string.IsNullOrWhiteSpace(Row.Ticket_Id) ? NullIfBlank(Row.Ticket_Key) : Row.Ticket_Id;

        private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static readonly string[] StepOrder = ["explain", "plan", "planReview", "implement", "testing", "codeReview"];

    /// <summary>The turns that the period totals count.</summary>
    private static List<UsageTurnRow> InPeriod(List<UsageTurnRow> rows, long periodStartMs, long periodEndMs) =>
        [.. rows.Where(r => r.Started_At > 0 && r.Started_At >= periodStartMs && r.Started_At <= periodEndMs)];

    private async Task<List<AttributedTurn>> AttributeAsync(List<UsageTurnRow> rows, CancellationToken ct)
    {
        var sessionIds = rows.Select(r => r.Session_Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var runs = (await stepRuns.ListBySessionsAsync(sessionIds, ct).ConfigureAwait(false)).ToLookup(r => r.SessionId, StringComparer.Ordinal);
        return [.. rows.Select(r => new AttributedTurn(r, r.Session_Id is { } id ? FindRun(runs[id], r.Started_At) : null))];
    }

    /// <summary>The run of this session that was active when the turn started. A turn before, between or after the runs has none.</summary>
    internal static StepRunSpan? FindRun(IEnumerable<StepRunSpan> runs, long startedAt) =>
        runs.LastOrDefault(r => r.StartedAt <= startedAt && (r.EndedAt is not { } end || startedAt <= end));

    private static UsageBreakdownDto BuildBreakdown(List<AttributedTurn> turns, Dictionary<string, TicketLookup> ticketsById)
    {
        var byTicket = turns
            .GroupBy(t => t.TicketRef, StringComparer.Ordinal)
            .Select(group =>
            {
                var list = group.ToList();
                var ticket = group.Key is { } id ? ticketsById.GetValueOrDefault(id) : null;
                return new TicketStepUsageDto(
                    group.Key,
                    ticket?.IssueKey ?? list.Select(t => t.Row.Ticket_Key).FirstOrDefault(k => !string.IsNullOrWhiteSpace(k)),
                    ticket?.Title,
                    Sum(list),
                    BySteps(list),
                    ByRework(list));
            })
            .OrderBy(t => t.TicketId is null)
            .ThenByDescending(t => t.Total.Tokens)
            .ThenBy(t => t.TicketKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new UsageBreakdownDto(BySteps(turns), ByRework(turns), byTicket);
    }

    private static List<StepUsageDto> BySteps(List<AttributedTurn> turns) =>
        [.. turns.GroupBy(t => t.Step, StringComparer.Ordinal)
            .Select(g => new StepUsageDto(g.Key, Sum(g)))
            .OrderBy(s => s.Step is null)
            .ThenBy(s => Array.IndexOf(StepOrder, s.Step) is var index and >= 0 ? index : StepOrder.Length)
            .ThenBy(s => s.Step, StringComparer.Ordinal)];

    private static ReworkUsageDto ByRework(List<AttributedTurn> turns) => new(
        Sum(turns.Where(t => t.Run is { Attempt: <= 1 })),
        Sum(turns.Where(t => t.Run is { Attempt: > 1 })),
        Sum(turns.Where(t => t.Run is null)));

    private static UsageAmountDto Sum(IEnumerable<AttributedTurn> turns)
    {
        var requests = 0;
        long tokens = 0;
        decimal? cost = null;
        long? time = null;
        foreach (var (row, _) in turns)
        {
            requests++;
            tokens += row.TotalTokens;
            if (EffectiveCost(row) is { } priced)
            {
                cost = (cost ?? 0m) + priced;
            }

            if (row.Is_Subagent == 0 && DurationMs(row) is { } duration)
            {
                time = (time ?? 0) + duration;
            }
        }

        return new UsageAmountDto(requests, tokens, cost, time);
    }

    /// <summary>What the totals count: the cost Claude Code reported, otherwise the estimate from public API prices.</summary>
    private static decimal? EffectiveCost(UsageTurnRow row) =>
        row.ProviderKind == ProviderKind.ClaudeCode ? row.ReportedCost ?? row.EstimatedCost : row.EstimatedCost;

    private static long? DurationMs(UsageTurnRow row) =>
        row.Ended_At is { } end && end >= row.Started_At ? end - row.Started_At : row.Model_Ms;

    // ================================================================ CSV

    private static readonly string[] CsvHeader =
    [
        "Time (UTC)", "Project", "Ticket", "Title", "Step", "Run", "Provider", "Model", "Status", "Input tokens", "Output tokens", "Total tokens",
        "Cache read tokens", "Duration (ms)", "Estimated API cost (USD)", "Cost source",
    ];

    /// <summary>One line per request of the same period and filters as <see cref="GetUsageAsync"/>, so its sums are the shown totals.</summary>
    public async Task<string> ExportCsvAsync(UsageQueryOptions query, CancellationToken ct = default)
    {
        var data = await LoadAsync(query, ct).ConfigureAwait(false);
        var turns = await AttributeAsync(InPeriod(data.Rows, data.PeriodStartMs, data.PeriodEndMs), ct).ConfigureAwait(false);
        var csv = new CsvWriter();
        csv.WriteRow(CsvHeader);
        foreach (var turn in turns)
        {
            var row = turn.Row;
            var ticket = row.Ticket_Id is { } id ? data.TicketsById.GetValueOrDefault(id) : null;
            var reported = row.ProviderKind == ProviderKind.ClaudeCode && row.ReportedCost is not null;
            var cost = EffectiveCost(row);
            csv.WriteRow(
                DateTimeOffset.FromUnixTimeMilliseconds(row.Started_At).UtcDateTime,
                row.Project_Id is { } projectId ? data.ProjectNames.GetValueOrDefault(projectId) ?? projectId : null,
                ticket?.IssueKey ?? row.Ticket_Key,
                ticket?.Title,
                turn.Step ?? "Unattributed",
                turn.Run switch
                {
                    null => "Unattributed",
                    { Attempt: > 1 } run => $"Rework (run {run.Attempt})",
                    _ => "First run",
                },
                ProviderWireNames.ToWireName(row.ProviderKind),
                row.Model,
                row.Status,
                row.Input_Tokens,
                row.Output_Tokens,
                row.TotalTokens,
                row.Cache_Read_Tokens,
                DurationMs(row),
                cost,
                cost is null ? null : reported ? "reported" : "estimated");
        }

        return csv.ToString();
    }
}
