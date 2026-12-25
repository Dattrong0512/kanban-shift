namespace KanbanShift.Modules.Sessions.SlashCommands;

/// <summary>Static built-in slash command catalog for Claude Code 2.x.</summary>
internal static class ClaudeBuiltInCommands
{
    public static readonly IReadOnlyList<SlashCommandDto> All =
    [
        // App-handled commands that map to existing KanbanShift features.
        App("model", "Switch provider, model or reasoning effort.", "[model]", SlashCommandAppActions.Model),
        App("effort", "Change the reasoning effort level.", "[low|medium|high|max]", SlashCommandAppActions.Model),
        App("permissions", "Change tool permission mode for this ticket.", null, SlashCommandAppActions.Permissions),
        App("compact", "Summarize older messages to free context space.", "[instructions]", SlashCommandAppActions.Compact),
        App("clear", "Start a fresh conversation.", null, SlashCommandAppActions.Clear),
        App("context", "Show current context window usage.", null, SlashCommandAppActions.Stats),
        App("cost", "Show token usage and reported cost.", null, SlashCommandAppActions.Stats),
        App("usage", "Show session token and context statistics.", null, SlashCommandAppActions.Stats),
        App("status", "Show session status, model and usage.", null, SlashCommandAppActions.Stats),
        App("diff", "Open workspace file changes.", null, SlashCommandAppActions.Diff),
        App("plan", "Open the ticket plan.", null, SlashCommandAppActions.Plan),

        // Commands accepted over structured stream-json when not overridden by live init.slash_commands.
        Send("init", "Generate or update a project CLAUDE.md guide.", null),
        Send("pr-comments", "Inspect pull request review comments.", null),
        Send("security-review", "Check recent changes for security issues.", null),
        Send("release-notes", "View recent Claude Code release notes.", null),

        // Interactive CLI-only commands.
        Terminal("review", "Review a pull request in the interactive CLI.", "[pr]"),
        Terminal("help", "Show interactive CLI help and shortcuts.", null),
        Terminal("config", "Open Claude Code settings in the terminal.", null),
        Terminal("login", "Sign in or switch Claude account.", null),
        Terminal("logout", "Sign out of the current Claude account.", null),
        Terminal("doctor", "Check the Claude Code installation.", null),
        Terminal("mcp", "Inspect and manage MCP servers in the terminal.", null),
        Terminal("memory", "Edit Claude memory files in the terminal.", null),
        Terminal("hooks", "Inspect and edit Claude Code hooks.", null),
        Terminal("agents", "Manage custom subagents in the terminal.", null),
        Terminal("skills", "List and manage installed Claude skills.", null),
        Terminal("plugin", "Manage Claude Code plugins in the terminal.", null),
        Terminal("resume", "Pick and resume an earlier CLI session.", "[session]"),
        Terminal("rewind", "Rewind conversation and file edits.", null),
        Terminal("export", "Export the conversation transcript.", "[filename]"),
        Terminal("rename", "Rename the current CLI session.", "[name]"),
        Terminal("add-dir", "Add an extra working directory in the terminal.", "<path>"),
        Terminal("vim", "Toggle Vim editing mode in the terminal.", null),
        Terminal("theme", "Change the terminal color theme.", null),
        Terminal("fast", "Toggle fast output mode in the terminal.", null),
        Terminal("bug", "Report a Claude Code issue.", null),
        Terminal("feedback", "Send feedback about Claude Code.", null),
        Terminal("stats", "View CLI activity statistics in the terminal.", null),
        Terminal("tasks", "View background tasks in the terminal.", null),
        Terminal("copy", "Copy the last response in the terminal.", null),
        Terminal("ide", "Manage IDE integration in the terminal.", null),
        Terminal("install-github-app", "Set up the Claude GitHub app.", null),
        Terminal("terminal-setup", "Configure terminal key bindings.", null),
        Terminal("exit", "Exit the interactive CLI session.", null),
    ];

    private static SlashCommandDto App(string name, string description, string? hint, string appAction) =>
        new(name, description, hint, SlashCommandSources.BuiltIn, SlashCommandActions.App, appAction);

    private static SlashCommandDto Send(string name, string description, string? hint) =>
        new(name, description, hint, SlashCommandSources.BuiltIn, SlashCommandActions.Send);

    private static SlashCommandDto Terminal(string name, string description, string? hint) =>
        new(name, description, hint, SlashCommandSources.BuiltIn, SlashCommandActions.Terminal);
}
