# AI agent configuration, repository manifests, and global defaults

KanbanShift stores all active AI agent configuration in SQLite as the single source of truth ([D25](decisions.md#d25-provider-agnostic-hook-engine), [D32](decisions.md#d32-repository-configuration-manifests-and-global-default-trust-rules)). Nothing executes or gets injected into agent sessions until you review its exact definition and explicitly select **Trust and enable** (or **Approve** for verification commands). Editing a skill, hook, or MCP read tool creates a disabled revision that must be trusted again. A project-scoped entry always masks a global entry of the same kind and name, including when the project entry is disabled.

## Settings → AI agent (per project)

Open **Settings → AI agent** for the active project. Configuration is organized into six tabs:

| Tab | What it configures |
| --- | --- |
| **Overview** | Read-only effective-configuration preview for any workflow step and provider |
| **Skills** | Reusable `SKILL.md` instructions exposed via the step-brief catalog and `kanbanshift_get_skill` |
| **Hooks** | Provider-agnostic lifecycle hooks across 14 workflow events plus **Recent hook runs** |
| **Tools & permissions** | Per-project approval defaults, project MCP read tools, and custom permission rules |
| **Verification** | Approved build and test commands executed during **Testing** |
| **Memory** | Verified project conventions and embedding search settings ([D22](decisions.md#d22-project-memory-and-optional-local-embeddings)) |

### Overview (effective-config preview)

The **Overview** tab calls `GET /api/projects/{projectId}/agent-config/preview?step=<step>&provider=<provider>` to preview the exact configuration resolved for a chosen workflow step (`backlog`, `explain`, `plan`, `planReview`, `implement`, `testing`, `codeReview`, or `done`) and provider (`claudeCode`, `codex`, or `geminiCli`) without running any hook, command, or agent:

- **Skill catalog**: lists active matching skills with `Global` / `Project` scope and `overrides Global` badges, along with the **Step brief character budget** meter (`1,500` characters) and an explicit omitted count when matching skills exceed the budget.
- **Hooks**: lists hooks matching the selected step's lifecycle events, showing scope, status (**Active**, **Disabled**, or **Needs review**), **Blocking**, and `overrides Global`.
- **Permissions & approval**: shows the project's default approval level for the selected provider, the effective approval mode (forcing **Read only** on read-only steps regardless of the project default), built-in D15 **Always denied** and **Allowed without asking** tiers, and active project custom rules (ticket-only rules are excluded).
- **MCP tools**: lists granted read-only tools grouped into **KanbanShift tools**, **Jira tools** (with Jira connection status), and **Project read tools**.
- **Memory**: shows the verified memory note count and whether verified project notes are eligible for injection into the selected step brief (note bodies stay in the **Memory** tab).
- **Verification**: summarizes how approved verification commands apply to **Testing** and write steps.

### Live JSON preview & editor

The **Skills**, **Hooks**, **Tools & permissions**, **Verification**, and **Memory** tabs pair the form UI with a side-by-side live JSON preview and direct editor (**Apply**, **Format**, **Reset**, and copy). The manifest-backed editors validate live against the shared JSON Schema at [`docs/schema/kanbanshift.schema.json`](schema/kanbanshift.schema.json) (also served at `GET /api/agent-config/schema`). Any newly created or modified skill, hook, or MCP read tool applied through the JSON editor remains disabled until you review and trust it.

### Skills

Skills are snapshots of pasted Markdown or an imported `SKILL.md` file (up to `16,000` characters). Scope each skill by workflow step (`*` or specific steps) and provider (`*`, `claudeCode`, `codex`, `geminiCli`).

Each step brief includes only an untrusted skill catalog — name, version, and a single-line description (up to `160` characters, taken from YAML front matter `description:` or the first non-empty line without leading `#`) — within a `1,500`-character budget, reporting an explicit omitted count instead of truncating silently ([D24](decisions.md#d24-two-channel-context-injection-without-workspace-files)). Agents load the full trusted skill body on demand through the read-only `kanbanshift_get_skill` MCP tool, scoped to the session's project, provider, and workflow step (standalone chat sessions only see skills with step `*`).

### Hooks

Lifecycle hooks run inside KanbanShift across 14 workflow events independently of any CLI's native hooks ([D25](decisions.md#d25-provider-agnostic-hook-engine)):

- `BeforeTicketStart`, `BeforeWorkflowStart`, `AfterWorkflowComplete`
- `BeforeStepStart`, `AfterStepComplete`
- `BeforeAgentStart`, `AfterAgentResponse`
- `OnPlanRejected`, `OnCodeRejected`, `OnReworkRequested`
- `BeforeTesting`, `AfterTesting`
- `OnError`, `OnSessionCancelled`

Global hooks run before project hooks, ordered by `order` (`0–999`, default `10`). Only `Before*` events can set `blocking: true`. Hooks run in the ticket workspace by default, or in the project repository root when `repoRoot` is `true`, with a timeout of `1–300` seconds (default `60`).

Supported hook commands are single inline commands only: `echo`, `ver`, `dir`, `git status`/`diff`/`log`/`rev-parse`, and `dotnet build`/`test`/`format`. Shell chains (`&`, `|`, `<`, `>`, `^`, `%`, `!`) and multi-line scripts are rejected; build commands execute project code and require a trusted repository. Check **Recent hook runs** for redacted output and status.

### Tools & permissions

- **Default approval levels**: set the per-project starting approval level per provider — **Ask every time** (default), **Auto-approve edits**, or **Full access** (requires a one-time per-project risk confirmation dialog) ([D15](decisions.md#d15-two-layer-agent-permission-policy-and-approval-modes)). Read-only steps and legacy Gemini CLI builds always enforce **Read only**.
- **Project MCP read tools**: register project-scoped read-only MCP tools with a name starting with `get`, `list`, `search`, or `read` (max 64 characters; letters, digits, hyphens, or underscores) and an HTTPS or loopback HTTP endpoint without credentials, query strings, fragments, or `atlassian.com` hosts (timeout `1–300` seconds, default `60`). Trust grants permission to send arguments to that server, and the KanbanShift MCP Proxy verifies read-only and non-destructive annotations at call time ([D14](decisions.md#d14-read-only-kanbanshift-mcp-proxy-for-agents)). Only trust servers you control or have reviewed. Jira stays read-only.
- **Permission rules**: built-in D15 **Always denied** guardrails (`git commit`, `git push`, `git merge`, `git rebase`, `git reset --hard`, `git clean`, branch/worktree mutations, credential access, pipe-to-shell, and out-of-workspace writes) can never be overridden. Add custom project `allow` or `deny` rules for a normalized `command` prefix (optional trailing `*`; `*` alone is rejected) or a single `tool` name without spaces; custom rules apply first and `deny` wins.

### Verification

Approve project build and test commands that KanbanShift runs directly in the ticket workspace during **Testing** ([D10](decisions.md#d10-verification-testing)). Use **Detect from repository** to suggest commands from build files, review repository suggestions from `.kanbanshift/verification.json`, or add custom commands with an optional workspace-relative `cwd`, `timeoutSeconds` (`5–7200`, default `600`), and `required` flag.

## Repository manifests (`.kanbanshift/`)

A repository can check in configuration suggestions under `.kanbanshift/` at the **project repository root** — never in ticket worktrees ([D24](decisions.md#d24-two-channel-context-injection-without-workspace-files), [D32](decisions.md#d32-repository-configuration-manifests-and-global-default-trust-rules)). Every manifest format is formally specified in [`docs/schema/kanbanshift.schema.json`](schema/kanbanshift.schema.json) (also served at `GET /api/agent-config/schema`).

| Path | Contents |
| --- | --- |
| `.kanbanshift/skills/<name>.md` | Markdown skill with optional YAML front matter (`description`, `steps`, `providers`) |
| `.kanbanshift/hooks.json` | Lifecycle hook suggestions (array or `{ "hooks": [...] }`) plus optional `.kanbanshift/<name>.cmd` |
| `.kanbanshift/verification.json` | Verification command suggestions (`{ "commands": [...] }`) |
| `.kanbanshift/permissions.json` | Custom project permission rule suggestions (`{ "rules": [...] }`) |
| `.kanbanshift/mcp.json` | Project read-only MCP tool suggestions (`{ "tools": [...] }`) |

### Manifest examples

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

**`.kanbanshift/hooks.json`**

```json
[
  { "name": "status", "event": "BeforeStepStart", "command": "git status --short" },
  { "name": "verify", "event": "BeforeTesting", "script": true, "blocking": true, "timeout": 120 }
]
```

For `"script": true`, place a single allowed inline command (such as `dotnet test`) in `.kanbanshift/verify.cmd` matching the hook name. Each entry specifies either `command` or `"script": true`, never both. KanbanShift snapshots the reviewed command text and never executes scripts by path.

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
      "definition": {
        "endpoint": "https://example.invalid/mcp",
        "timeout": 60
      }
    }
  ]
}
```

### Strict safety limits

When reading `.kanbanshift/` from the project repository root, KanbanShift rejects any file or directory that violates these checks:

- **Encoding**: strict UTF-8 text with no NUL bytes.
- **File size**: at most `64 KiB` (`65,536` bytes) per manifest or `.cmd` file (skills are also capped at `16,000` characters).
- **Ordinary files only**: symbolic links and Windows reparse points are rejected on `.kanbanshift/`, `.kanbanshift/skills/`, and every manifest file.
- **Entry cap**: at most `32` entries per manifest file and at most `32` `.md` files in `.kanbanshift/skills/`.
- **Secret redaction**: any manifest or field matching a detected secret or credential pattern is rejected.
- **Schema and policy validation**: validated against [`docs/schema/kanbanshift.schema.json`](schema/kanbanshift.schema.json) and D14/D15/D25 command and endpoint rules.

### Review, diff, trust, and automatic SHA-256 revocation

1. Repository suggestions appear in the **From repository** section inside the corresponding tab (`GET /api/projects/{projectId}/agent-config/suggestions`) labeled **New**, **Changed**, **Trusted**, or **Invalid**.
2. Select **Review** to inspect the full proposed manifest, its repository SHA-256 hash, and (when updating an existing definition) a line-by-line diff against your current configuration.
3. Select **Trust and enable** (`POST /api/projects/{projectId}/agent-config/suggestions/trust`) to persist and activate the reviewed snapshot bound to that exact `sourceHash`. If the repository file changes while you are reviewing it, KanbanShift rejects the request (`409 Conflict`) so you refresh and review the updated content.
4. Before running or resolving repository-backed skills, hooks, MCP read tools, verification commands, or permission rules, KanbanShift re-reads the project repository root and compares the stored `sourceHash`. If the file changed or was removed, trust is automatically revoked (disabling the rule or downgrading approval) until you review and trust it again.

### Export to repository

Select **Export to repository** in **Settings → AI agent** (`POST /api/projects/{projectId}/agent-config/export`) to share trusted project configuration with your team:

- **Dry-run diff preview first**: the dialog previews all target files with `dryRun: true`, showing **Create**, **Changed**, or **Unchanged** status and diffs before anything touches disk.
- **Trusted project config only**: exports only active project-scoped skills, hooks, and MCP read tools, approved verification commands, and enabled custom project permission rules. Global defaults, disabled/untrusted drafts, and ticket-only rules are never exported.
- **Explicit overwrite confirmation**: if existing files in `.kanbanshift/` differ from the proposed output, the server returns `409 Conflict` until you review the diff and explicitly confirm overwriting changed files (`overwrite: true`).
- **Safe atomic writes without Git mutations**: files are checked against the `64 KiB`, `32`-entry, secret-redaction, and no-reparse-point rules and written atomically to the project repository root. Export never commits, stages, or pushes to Git ([D26](decisions.md#d26-done-means-verified-git-delivery-is-always-user-initiated)) and never writes into ticket worktrees ([D24](decisions.md#d24-two-channel-context-injection-without-workspace-files)).

## Settings → Global defaults

Open **Settings → Global defaults** to manage cross-project **skills** and **hooks** shared across all KanbanShift projects (`GET /api/agent-config/global`, `PUT /api/agent-config/global`, `POST /api/agent-config/global/{id}`). MCP read tools, verification commands, and permission rules remain project-scoped.

- **Cross-project usage tracking**: each global entry reports `Used by N projects` (active global entries with no same-name project override) and `Overridden in ...` (projects that define a same-name project entry masking the global rule, even if disabled).
- **Review-first global edits**: creating or editing a global skill or hook saves a disabled, untrusted revision until explicitly reviewed and trusted against its version and content hash.
- **Copy to projects…** (`POST /api/agent-config/{id}/copy`): copies a global or project skill or hook into one or more selected projects.
- **Promote to global** (`POST /api/agent-config/{id}/promote`): copies a project skill or hook into global defaults.

Both **Copy to projects…** and **Promote to global** clear any repository `sourceHash` and always create **disabled, untrusted** copies in the destination scope so every target must be explicitly reviewed and trusted before taking effect ([D32](decisions.md#d32-repository-configuration-manifests-and-global-default-trust-rules)).
