namespace KanbanShift.Modules.Sessions.SlashCommands;

/// <summary>
/// Static built-in slash command catalog for Antigravity CLI 1.6 (<c>agy</c>) and Gemini CLI.
/// Structured sessions run over ACP, which reports live supported commands via <c>available_commands_update</c>.
/// </summary>
internal static class GeminiBuiltInCommands
{
    public static readonly IReadOnlyList<SlashCommandDto> All =
    [
        // App-handled commands that map to existing KanbanShift features.
        App("model", "Switch provider, model or reasoning effort.", "[model]", SlashCommandAppActions.Model),
        App("effort", "Change the reasoning effort level.", "[low|medium|high]", SlashCommandAppActions.Model),
        App("permissions", "Change tool permission mode for this ticket.", null, SlashCommandAppActions.Permissions),
        App("compact", "Summarize older messages to free context space.", null, SlashCommandAppActions.Compact),
        App("clear", "Start a new conversation.", null, SlashCommandAppActions.Clear),
        App("new", "Start a new conversation.", null, SlashCommandAppActions.Clear),
        App("status", "Show session status and context usage.", null, SlashCommandAppActions.Stats),
        App("stats", "Show token usage and context statistics.", null, SlashCommandAppActions.Stats),
        App("diff", "Open workspace file changes.", null, SlashCommandAppActions.Diff),
        App("plan", "Open the ticket plan.", null, SlashCommandAppActions.Plan),

        // Interactive CLI commands (upgraded to send when reported by live ACP available_commands_update).
        Terminal("help", "Show interactive CLI commands and shortcuts.", null),
        Terminal("review", "Review workspace changes in the terminal.", null),
        Terminal("init", "Generate a project context file in the terminal.", null),
        Terminal("memory", "Inspect or refresh CLI memory in the terminal.", "[show|refresh|add]"),
        Terminal("mcp", "Inspect configured MCP servers in the terminal.", null),
        Terminal("tools", "List available CLI tools in the terminal.", null),
        Terminal("extensions", "Manage CLI extensions in the terminal.", null),
        Terminal("skills", "List available skills in the terminal.", null),
        Terminal("workflows", "List available workflows in the terminal.", null),
        Terminal("settings", "Open CLI settings in the terminal.", null),
        Terminal("theme", "Change the terminal color theme.", null),
        Terminal("auth", "Manage sign-in and authentication in the terminal.", null),
        Terminal("chat", "Save or resume CLI conversations in the terminal.", "[save|resume|list]"),
        Terminal("resume", "Resume an earlier CLI session in the terminal.", null),
        Terminal("compress", "Compress conversation history in the terminal.", null),
        Terminal("restore", "Restore a workspace checkpoint in the terminal.", null),
        Terminal("copy", "Copy the last response in the terminal.", null),
        Terminal("bug", "File a CLI bug report.", null),
        Terminal("about", "Show CLI version and environment details.", null),
        Terminal("quit", "Exit the interactive CLI session.", null),
    ];

    private static SlashCommandDto App(string name, string description, string? hint, string appAction) =>
        new(name, description, hint, SlashCommandSources.BuiltIn, SlashCommandActions.App, appAction);

    private static SlashCommandDto Terminal(string name, string description, string? hint) =>
        new(name, description, hint, SlashCommandSources.BuiltIn, SlashCommandActions.Terminal);
}
