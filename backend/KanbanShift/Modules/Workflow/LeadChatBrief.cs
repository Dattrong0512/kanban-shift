using System.Text;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D45: what the Lead reads before it answers a question in the side chat, and the shape of its answer.</summary>
internal static class LeadChatBrief
{
    private const int DescriptionBudget = 3000;
    private const int PlanBudget = 8000;
    private const int HistoryBudget = 8000;
    private const int MaxAnswer = 20_000;
    private const int MaxSummary = 500;
    private const int MaxProposalText = 10_000;

    public const string Schema = """
        {"type":"object","additionalProperties":false,"required":["answer"],
         "properties":{
           "answer":{"type":"string"},
           "proposal":{
             "type":["object","null"],
             "additionalProperties":false,
             "required":["kind","summary","instructions","impact","unchanged"],
             "properties":{
               "kind":{"type":"string","enum":["code","scope"]},
               "summary":{"type":"string"},
               "instructions":{"type":"string"},
               "impact":{"type":"string"},
               "unchanged":{"type":"string"}
             }
           }
         }}
        """;

    public sealed record Proposal(string Kind, string Summary, string Instructions, string Impact, string Unchanged);

    public sealed record Answer(string Text, Proposal? Proposal = null);

    public static string Build(TicketDetailDto ticket, WorkflowDto workflow, IReadOnlyList<LeadChatWorkerDto> workers, IReadOnlyList<LeadMessageDto> history)
    {
        var b = new StringBuilder();
        b.AppendLine("KanbanShift side chat with the Lead.");
        b.AppendLine("You are the Lead of this ticket. The user asks you something while the workflow goes on. This conversation is a copy: nothing you say or do here reaches the running step or its agents.");
        b.AppendLine(StepContracts.UntrustedRule);
        b.AppendLine("Only read. Do not change files, do not start commands that change anything, and do not send messages to other agents.");
        b.AppendLine("If the user asks to change the plan, scope, assignment, or code (even a small change like adding a test), return a proposal object explaining kind ('code' or 'scope'), summary, instructions, impact, and unchanged. For read-only progress questions, set proposal to null.");
        b.AppendLine("The facts below are newer than the rest of this conversation. Say so when you do not know something. Never say that a change is done or planned because the user asked for it here; nothing happens until the user explicitly approves the proposal.");
        b.AppendLine("Answer with JSON matching the provided schema.");
        b.AppendLine();

        b.Append("Ticket ").Append(ticket.IssueKey).Append(" (ticket version ").Append(ticket.Version).Append(", workflow revision ").Append(workflow.Revision).AppendLine(")");
        UntrustedData.AppendBlock(b, "jira-ticket", $"Title: {ticket.Title}\n{Cut(ticket.Description, DescriptionBudget)}");
        b.Append("The workflow is at ").Append(WorkflowEngine.ColumnDb(workflow.Column)).Append(", state ").Append(WorkflowEngine.SubstateDb(workflow.Substate));
        if (workflow.Reason is { } reason)
        {
            b.Append(" (").Append(reason).Append(')');
        }

        b.AppendLine(".");
        if (workers.Count > 0)
        {
            UntrustedData.AppendBlock(b, "team-status", string.Join('\n', workers.Select(w => $"- {w.Label}: {w.Status}{(w.Task is null ? "" : ", " + w.Task)}")));
        }

        if (workflow.Plan is { } plan)
        {
            b.Append("Current plan v").Append(plan.Version).AppendLine(":");
            UntrustedData.AppendBlock(b, "plan", Cut(plan.Markdown, PlanBudget));
        }

        if (history.Count > 0)
        {
            b.AppendLine("Earlier in this side chat:");
            UntrustedData.AppendBlock(b, "side-chat", History(history));
        }

        return b.ToString();
    }

    /// <summary>The newest messages that fit, oldest first.</summary>
    private static string History(IReadOnlyList<LeadMessageDto> history)
    {
        var lines = new List<string>();
        var length = 0;
        foreach (var message in history.Reverse().Where(m => m.Answer is not null))
        {
            var line = $"User: {message.Text}\nLead: {message.Answer}";
            length += line.Length;
            if (length > HistoryBudget)
            {
                break;
            }

            lines.Add(line);
        }

        lines.Reverse();
        return string.Join('\n', lines);
    }

    /// <summary>Null when the answer does not have the shape of <see cref="Schema"/>.</summary>
    public static Answer? Parse(JsonNode? node)
    {
        if (node is not JsonObject o || StepContracts.Str(o["answer"])?.Trim() is not { Length: > 0 } text)
        {
            return null;
        }

        Proposal? proposal = null;
        if (o.TryGetPropertyValue("proposal", out var raw) && raw is not null)
        {
            if (ParseProposal(raw) is not { } parsed)
            {
                return null;
            }

            proposal = parsed;
        }

        return new Answer(Cut(text, MaxAnswer), proposal);
    }

    private static Proposal? ParseProposal(JsonNode node)
    {
        if (node is not JsonObject o)
        {
            return null;
        }

        var kind = StepContracts.Str(o["kind"])?.Trim();
        var summary = StepContracts.Str(o["summary"])?.Trim();
        var instructions = StepContracts.Str(o["instructions"])?.Trim();
        var impact = StepContracts.Str(o["impact"])?.Trim();
        var unchanged = StepContracts.Str(o["unchanged"])?.Trim();
        if (kind is not (LeadProposalKinds.Code or LeadProposalKinds.Scope)
            || string.IsNullOrEmpty(summary)
            || string.IsNullOrEmpty(instructions)
            || string.IsNullOrEmpty(impact)
            || string.IsNullOrEmpty(unchanged))
        {
            return null;
        }

        return new Proposal(
            kind,
            Cut(summary, MaxSummary),
            Cut(instructions, MaxProposalText),
            Cut(impact, MaxProposalText),
            Cut(unchanged, MaxProposalText));
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "\n[cut by KanbanShift]";
}
