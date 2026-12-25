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

    private static AttributedTurn Attribute(UsageTurnRow row, ILookup<string, StepRunSpan> runs) =>
        new(row, row.Session_Id is { } id ? FindRun(runs[id], row.Started_At) : null);

    /// <summary>The run of this session that was active when the turn started. A turn before, between or after the runs has none.</summary>
    internal static StepRunSpan? FindRun(IEnumerable<StepRunSpan> runs, long startedAt) =>
        runs.LastOrDefault(r => r.StartedAt <= startedAt && (r.EndedAt is not { } end || startedAt <= end));

    private sealed class Amount
    {
        internal int Requests;
        internal long Tokens;
        internal decimal? Cost;
        internal long? Time;

        internal void Add(UsageTurnRow row, decimal? cost, long? duration)
        {
            Requests++;
            Tokens += row.TotalTokens;
            if (cost is { } priced)
            {
                Cost = (Cost ?? 0) + priced;
            }
            if (duration is { } ms)
            {
                Time = (Time ?? 0) + ms;
            }
        }

        internal UsageAmountDto Result() => new(Requests, Tokens, Cost, Time);
    }

    private sealed class StepTotals
    {
        internal readonly Amount Total = new();
        internal string? TicketKey;
        private readonly Dictionary<string, Amount> _steps = new(StringComparer.Ordinal);
        private readonly Amount[] _rework = [new(), new(), new()];

        internal void Add(AttributedTurn turn, decimal? cost, long? duration)
        {
            var key = turn.Step ?? "";
            if (!_steps.TryGetValue(key, out var step))
            {
                step = new Amount();
                _steps.Add(key, step);
            }
            if (TicketKey is null && !string.IsNullOrWhiteSpace(turn.Row.Ticket_Key))
            {
                TicketKey = turn.Row.Ticket_Key;
            }

            Total.Add(turn.Row, cost, duration);
            step.Add(turn.Row, cost, duration);
            _rework[turn.Run switch { null => 2, { Attempt: > 1 } => 1, _ => 0 }].Add(turn.Row, cost, duration);
        }

        internal List<StepUsageDto> Steps() =>
            [.. _steps.Select(pair => new StepUsageDto(pair.Key.Length == 0 ? null : pair.Key, pair.Value.Result()))
                .OrderBy(s => s.Step is null)
                .ThenBy(s => Array.IndexOf(StepOrder, s.Step) is var index and >= 0 ? index : StepOrder.Length)
                .ThenBy(s => s.Step, StringComparer.Ordinal)];

        internal ReworkUsageDto Rework() => new(_rework[0].Result(), _rework[1].Result(), _rework[2].Result());
    }

    private sealed class Breakdown
    {
        private readonly StepTotals _all = new();
        private readonly Dictionary<string, StepTotals> _tickets = new(StringComparer.Ordinal);

        internal void Add(AttributedTurn turn)
        {
            var key = turn.TicketRef ?? "";
            if (!_tickets.TryGetValue(key, out var group))
            {
                group = new StepTotals();
                _tickets.Add(key, group);
            }

            var cost = EffectiveCost(turn.Row);
            var duration = turn.Row.Is_Subagent == 0 ? DurationMs(turn.Row) : null;
            _all.Add(turn, cost, duration);
            group.Add(turn, cost, duration);
        }

        internal UsageBreakdownDto Result(Dictionary<string, TicketLookup> ticketsById)
        {
            var tickets = _tickets.Select(pair =>
            {
                var ticket = ticketsById.GetValueOrDefault(pair.Key);
                var group = pair.Value;
                return new TicketStepUsageDto(pair.Key.Length == 0 ? null : pair.Key, ticket?.IssueKey ?? group.TicketKey,
                    ticket?.Title, group.Total.Result(), group.Steps(), group.Rework());
            }).OrderBy(t => t.TicketId is null).ThenByDescending(t => t.Total.Tokens).ThenBy(t => t.TicketKey, StringComparer.OrdinalIgnoreCase);
            return new(_all.Steps(), _all.Rework(), [.. tickets]);
        }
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
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction(deferred: true);
        var data = await LoadAsync(c, tx, query, ct).ConfigureAwait(false);
        var turns = data.Rows.Where(row => row.Started_At > 0 && row.Started_At >= data.PeriodStartMs && row.Started_At <= data.PeriodEndMs)
            .Select(row => Attribute(row, data.Runs));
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
