# Project automation

Open **Settings → Project → Automation** for the selected project. Save an entry, expand it and review the full text before selecting **Trust and enable**. Editing it creates a disabled revision. A project entry masks a global entry of the same kind and name, including when disabled.

Skills are snapshots of pasted Markdown or an imported SKILL.md. Choose a workflow step and provider to narrow their use. The combined skill text in a step is limited to 4,000 characters and marked as untrusted input.

For a project MCP tool, provide its exact read-tool name and an HTTPS or loopback endpoint without credentials. Trust grants permission to send arguments to that server. The proxy also checks its read-only and non-destructive annotations at call time. Only trust servers you control or have reviewed. Jira stays read-only.

## Repository hooks

A project can suggest commands in `.kanbanshift/hooks.json` at its repository root.

```json
[
  { "name": "status", "event": "BeforeStepStart", "command": "git status --short" },
  { "name": "verify", "event": "BeforeTesting", "script": true, "blocking": true, "timeout": 120 }
]
```

For the second entry, put a single command such as `dotnet test` in `.kanbanshift/verify.cmd`. The file name matches the suggestion name. Each entry specifies either a command or a script. There are at most 32 entries. The manifest and command files must be UTF-8, at most 64 KiB each, and ordinary files. Reparse points are rejected.

Select **Review** to inspect a suggestion. Saving replaces the project definition of that name, then requires explicit trust. The app compares the saved definition and source hash to the repository before running. Changes or a missing source disable the grant. Only the reviewed command snapshot runs, never a script by path.

Only Before events can block a step. Hooks run in the ticket workspace by default. Set `repoRoot` to true for the project root. The default timeout is 60 seconds. Check **Recent hook runs** for results. Supported commands include echo, ver, dir, git status/diff/log/rev-parse and dotnet build/test/format. Build commands run project code and require a trusted repository. Shell chains and multi-line scripts are rejected.
