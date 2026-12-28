# AI agent configuration, repository manifests, and global defaults

KanbanShift stores active AI agent configuration in SQLite as the single source of truth ([D25](decisions.md#d25-provider-agnostic-hook-engine), [D32](decisions.md#d32-repository-configuration-manifests-and-global-default-trust-rules)). Nothing runs or is injected until you review it and click **Trust and enable** (or **Approve** for verification commands). Editing an entry creates a disabled revision that must be trusted again. Project entries always mask global entries of the same kind and name, even when disabled.

## Settings → AI agent (per project)

| Tab | Configures |
| --- | --- |
| **Overview** | Effective-config preview (`GET /api/projects/{projectId}/agent-config/preview?step=<step>&provider=<provider>`) without running hooks or agents |
| **Skills** | Reusable `SKILL.md` instructions (step-brief catalog + `kanbanshift_get_skill`) |
| **Hooks** | Lifecycle hooks across 16 workflow events and **Recent hook runs** |
| **Tools & permissions** | Per-project approval defaults, project MCP read tools, and custom permission rules |
| **Verification** | Approved build and test commands run during **Testing** |
| **Memory** | Verified project notes and embedding search settings ([D22](decisions.md#d22-project-memory-and-optional-local-embeddings)) |

Form tabs include a side-by-side live JSON editor (**Apply**, **Format**, **Reset**, copy) validated against [`docs/schema/kanbanshift.schema.json`](schema/kanbanshift.schema.json) (`GET /api/agent-config/schema`). Changes applied via JSON stay disabled until trusted.

- **Overview preview:** shows matching skills (with `overrides Global` badges and the `1,500`-char brief budget/omitted count), hooks, effective approval mode (**Read only** forced on read-only steps), D15 built-in and custom rules (excluding ticket-only rules), grouped MCP read tools (KanbanShift, Jira with connection status, Project), verified memory count, and verification summary.
- **Skills:** use **Import SKILL.md** or paste Markdown (up to `16,000` chars), scoped by step (`*` or specific steps) and provider (`*`, `claudeCode`, `codex`, `geminiCli`). Step briefs carry only a bounded untrusted catalog (name, version, 160-char description within `1,500` chars, explicit omitted count); agents fetch full trusted bodies via `kanbanshift_get_skill`. In a running ticket chat, open the slash menu and pick `/skill:<name>` to use a trusted skill on the next message. Ticket chat offers skills scoped to all steps and the current provider. [D24](decisions.md#d24-two-channel-context-injection-without-workspace-files).
- **Hooks:** use **Import hooks.json** for inline definitions, then **Trust and enable**. An active workflow reads the latest trusted hooks when it reaches the next lifecycle event. Events are shared by Claude Code, Codex, and Gemini CLI: `BeforeTicketStart`, `BeforeWorkflowStart`, `AfterWorkflowComplete`, `BeforeStepStart`, `AfterStepComplete`, `BeforeAgentStart`, `BeforeWorkerWorktree`, `BeforeWorkerSession`, `AfterAgentResponse`, `OnPlanRejected`, `OnCodeRejected`, `OnReworkRequested`, `BeforeTesting`, `AfterTesting`, `OnError`, `OnSessionCancelled`. Global runs before project by `order` (`0–999`, default `10`). Only `Before*` allows `blocking: true`. Runs in the ticket workspace (or repo root if `repoRoot: true`), timeout `1–300s` (default `60`). Allowed inline commands: `echo`, `ver`, `dir`, `git status`/`diff`/`log`/`rev-parse`, and `dotnet build`/`test`/`format` (no shell chains `&`, `|`, `<`, `>`, `^`, `%`, `!` or multi-line scripts; build commands require a trusted repository).
  - **Built in: protect existing tests.** On by default. It stops before Testing when existing tests were changed, renamed or deleted, until you approve the diff ([D35](decisions.md#d35-test-triage-test-protection-and-acceptance-checks)).
- **Tools & permissions:**
  - **Approval defaults:** **Ask every time** (default), **Auto-approve edits**, or **Full access** (one-time per-project risk dialog); read-only steps and legacy Gemini CLI always enforce **Read only** ([D15](decisions.md#d15-two-layer-agent-permission-policy-and-approval-modes)).
  - **Project MCP read tools:** name starting with `get`, `list`, `search`, or `read` (max 64 chars, `[A-Za-z0-9_-]`), HTTPS or loopback HTTP endpoint without credentials, query, fragment, or `atlassian.com` hosts, timeout `1–300s` (default `60`). The MCP Proxy enforces read-only/non-destructive annotations at call time ([D14](decisions.md#d14-read-only-kanbanshift-mcp-proxy-for-agents)).
  - **Permission rules:** built-in D15 rules are on by default. While an **Always denied** rule is on, it applies at every approval level and no custom `allow` rule can override it. You can turn off each built-in rule per project; turning off a denial asks you to confirm its risk first. Custom `allow`/`deny` rules match a command prefix (optional trailing `*`; bare `*` rejected) or single tool name. Enabled built-in denials win, then custom `deny` rules, then `allow` rules. These rules cover structured runs, not interactive terminals ([D15](decisions.md#d15-two-layer-agent-permission-policy-and-approval-modes)).
- **Verification:** use **Detect from repository**, review `.kanbanshift/verification.json`, or add commands with optional workspace-relative `cwd`, `timeoutSeconds` (`5–7200`, default `600`), and `required` flag ([D10](decisions.md#d10-verification-testing)). Set **Report file** to a JUnit XML or TRX file that the command writes to see single tests. Playwright and `dotnet test` on VSTest need no setting ([D34](decisions.md#d34-test-reports-and-evidence)).

## Repository manifests (`.kanbanshift/`)

Manifests are read strictly from the **project repository root** (never ticket worktrees) and validated against [`docs/schema/kanbanshift.schema.json`](schema/kanbanshift.schema.json).

| Path | Contents |
| --- | --- |
| `.kanbanshift/skills/<name>.md` | Skill Markdown with optional YAML front matter (`description`, `steps`, `providers`) |
| `.kanbanshift/hooks.json` | Hook array or `{ "hooks": [...] }`, optional `.kanbanshift/<name>.cmd` (`.sh` on macOS) |
| `.kanbanshift/verification.json` | `{ "commands": [...] }` |
| `.kanbanshift/permissions.json` | `{ "rules": [...] }` |
| `.kanbanshift/mcp.json` | `{ "tools": [...] }` |

### Examples

**`.kanbanshift/skills/my-skill.md`**
```markdown
---
description: "Check error handling and null guards in ABC services."
steps:
  - implement
  - codeReview
providers:
  - claudeCode
  - codex
---

Validate all public inputs and return explicit error codes instead of swallowing exceptions.
```

**`.kanbanshift/hooks.json`** (for `"script": true`, place one allowed inline command in `.kanbanshift/<name>.cmd`, or `<name>.sh` on macOS; KanbanShift snapshots the reviewed text and never runs scripts by path):
```json
[
  { "name": "status", "event": "BeforeStepStart", "command": "git status --short" },
  { "name": "verify", "event": "BeforeTesting", "script": true, "blocking": true, "timeout": 120 }
]
```

**`.kanbanshift/verification.json`**
```json
{
  "commands": [
    { "name": "Unit tests", "command": "npm test", "timeoutSeconds": 600, "required": true }
  ]
}
```

**`.kanbanshift/permissions.json`**
```json
{
  "rules": [
    { "decision": "allow", "kind": "command", "pattern": "npm run lint" },
    { "decision": "deny", "kind": "tool", "pattern": "webfetch" }
  ]
}
```

**`.kanbanshift/mcp.json`**
```json
{
  "tools": [
    {
      "name": "getOrders",
      "description": "Read order summaries for ABC.",
      "definition": { "endpoint": "https://example.invalid/mcp", "timeout": 60 }
    }
  ]
}
```

### Safety limits, trust, and export

- **Limits:** strict UTF-8 (no NUL bytes), max `64 KiB` (`65,536` bytes) per file (`16,000` chars for skills), max `32` entries per manifest and `32` skill files, no symlinks/reparse points, no detected secrets, and schema/D14/D15/D25 validation.
- **Review & SHA-256 revocation:** suggestions appear in **From repository** (`GET /api/projects/{projectId}/agent-config/suggestions`) as **New**, **Changed**, **Trusted**, or **Invalid**. **Review** shows the SHA-256 hash and diff; **Trust and enable** (`POST .../suggestions/trust`) binds trust to `sourceHash` (`409 Conflict` if changed mid-review). Modifying or removing the file automatically revokes trust before next use.
- **Export (`POST .../agent-config/export`):** always previews diffs with `dryRun: true` first (**Create** / **Changed** / **Unchanged**), exports only trusted project entries (no global defaults, drafts, or ticket-only rules), returns `409 Conflict` until `overwrite: true` confirms changed files, and writes atomically to the repo root without staging, committing, or pushing ([D26](decisions.md#d26-done-means-verified-git-delivery-is-always-user-initiated)).

## Settings → Global defaults

Manage cross-project **skills** and **hooks** (`GET /api/agent-config/global`, `PUT /api/agent-config/global`, `POST /api/agent-config/global/{id}`). MCP tools, verification commands, and permission rules remain project-scoped.

- Shows `Used by N projects` and `Overridden in ...` per entry.
- Edits save as disabled/untrusted until reviewed and trusted.
- **Copy to projects…** (`POST /api/agent-config/{id}/copy`) and **Promote to global** (`POST /api/agent-config/{id}/promote`) strip `sourceHash` and always create disabled, untrusted copies.

### Choose several steps once

Go to **Settings → Global defaults → Hooks** for all projects, or **AI agent → Hooks** for a project. Give the rule a name, choose **BeforeStepStart**, select **Plan** and **Implement**, and enter `git status --short`. Save, inspect the command and trust it. It runs once per selected step attempt regardless of which provider is assigned. Choose **BeforeWorkerWorktree** for each fresh implementation worker checkout or **BeforeWorkerSession** for each worker attempt. A blocking failure stops integration. Existing single-step and wildcard rules keep their behavior.

### Inspect installed tools

**Settings → Extensions** shows detected names and sources. Select Global or the current project. Filter by CLI and search by name or path. Refresh after editing a configuration. Discovery covers common Claude and Gemini JSON configuration keys, simple Codex TOML sections and hooks.json, and skill directories. This is a partial inventory. Unsupported formats and unreadable files are omitted. Native configuration and enabled KanbanShift workflow rules have separate trust boundaries. The inventory never executes tools or imports credentials.
