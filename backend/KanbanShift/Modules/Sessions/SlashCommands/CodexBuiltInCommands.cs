namespace KanbanShift.Modules.Sessions.SlashCommands;

/// <summary>
/// Static built-in slash command catalog for Codex CLI 0.17x.
/// Structured sessions run over <c>codex app-server</c>, where interactive TUI commands are not expanded on <c>turn/start</c>.
/// </summary>
internal static class CodexBuiltInCommands
{
    public static readonly IReadOnlyList<SlashCommandDto> All =
    [
        // App-handled commands that map to existing KanbanShift features.
        App("model", "Switch provider, model or reasoning effort.", "[model]", SlashCommandAppActions.Model),
        App("effort", "Change the reasoning effort level.", "[low|medium|high|xhigh]", SlashCommandAppActions.Model),
        App("approvals", "Change approval mode for workspace actions.", null, SlashCommandAppActions.Permissions),
        App("permissions", "Change permission mode for this ticket.", null, SlashCommandAppActions.Permissions),
        App("compact", "Summarize older messages to free context space.", null, SlashCommandAppActions.Compact),
        App("new", "Start a new conversation.", null, SlashCommandAppActions.Clear),
        App("clear", "Start a new conversation.", null, SlashCommandAppActions.Clear),
        App("status", "Show session status, model and context usage.", null, SlashCommandAppActions.Stats),
        App("diff", "Open workspace file changes.", null, SlashCommandAppActions.Diff),
        App("plan", "Open the ticket plan.", null, SlashCommandAppActions.Plan),

        // Interactive Codex TUI commands.
        Terminal("review", "Run an interactive code review in the terminal.", "[target]"),
        Terminal("init", "Create an AGENTS.md guide in the interactive CLI.", null),
        Terminal("mention", "Attach a file mention in the interactive CLI.", "<path>"),
        Terminal("mcp", "List configured MCP servers in the terminal.", null),
        Terminal("skills", "Browse available skills in the terminal.", null),
        Terminal("resume", "Resume a previous Codex session in the terminal.", "[session]"),
        Terminal("fork", "Fork the current Codex thread in the terminal.", null),
        Terminal("undo", "Undo recent Codex edits in the terminal.", null),
        Terminal("personality", "Change response style in the terminal.", null),
        Terminal("experimental", "Toggle experimental Codex features in the terminal.", null),
        Terminal("agent", "Switch active agent thread in the terminal.", null),
        Terminal("feedback", "Send feedback about Codex CLI.", null),
        Terminal("logout", "Sign out of the current Codex account.", null),
        Terminal("quit", "Exit the interactive Codex session.", null),
        Terminal("exit", "Exit the interactive Codex session.", null),
    ];

    private static SlashCommandDto App(string name, string description, string? hint, string appAction) =>
        new(name, description, hint, SlashCommandSources.BuiltIn, SlashCommandActions.App, appAction);

    private static SlashCommandDto Terminal(string name, string description, string? hint) =>
        new(name, description, hint, SlashCommandSources.BuiltIn, SlashCommandActions.Terminal);
}
