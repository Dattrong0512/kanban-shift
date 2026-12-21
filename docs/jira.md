# Jira integration and board source

KanbanShift reads Jira and Confluence exclusively through the official Atlassian Remote MCP Server (`https://mcp.atlassian.com/v2/mcp`) in strict read-only mode ([D13](decisions.md#d13-jira-and-confluence-via-atlassian-remote-mcp), [D28](decisions.md#d28-jira-only-tickets)). It never posts comments, transitions statuses, or edits issues in Jira.

## Connecting to Jira

Open **Jira** in the sidebar and connect in the **Atlassian connection** card:

- **Connect with Atlassian (OAuth 2.1):** browser sign-in with automatic token refresh.
- **Use an API token:** enter your Atlassian email, API token, and optional site hostname (for example `your-site.atlassian.net`).

Credentials stay in Windows Credential Manager, are redacted from logs, and are never exposed to agents — agents read Jira only through KanbanShift's read-only MCP Proxy ([D14](decisions.md#d14-read-only-kanbanshift-mcp-proxy-for-agents)). Pick a **Site** if your account has more than one.

## Loading tickets from a board source

Each KanbanShift project stores one board source (project key, view, and optional link).

### Choose a Jira project

- **Project picker:** lists visible projects via `executeRead` (`getVisibleJiraProjects`, backend-only) with a filter box. If unavailable or empty, it falls back to a **Jira project key** input (2–20 uppercase letters, digits, or underscores starting with a letter).
### Paste a Jira board or issue link

Paste a URL from your connected site into **Paste a board or issue link** and click **Resolve link** (`Enter`), or click **Load** directly. Links pointing to a different host or port are rejected locally and on the server before any upstream request.

| Link format | Example (`https://your-site.atlassian.net`) |
| --- | --- |
| Company-managed software board | `/jira/software/c/projects/ABC/boards/12` |
| Software board | `/jira/software/projects/ABC/boards/12` |
| Jira Core / Work Management | `/jira/core/projects/ABC/board` |
| Issue | `/browse/ABC-123` |
| Project | `/projects/ABC` |

### Board views and server-built JQL

| View | Shows | Server-built JQL (for `ABC`) |
| --- | --- | --- |
| **Active sprint** | Open-sprint issues by board rank | `project = "ABC" AND sprint in openSprints() ORDER BY Rank ASC` |
| **Backlog** | Unassigned or future-sprint non-Done issues | `project = "ABC" AND (sprint is EMPTY OR sprint in futureSprints()) AND statusCategory != Done ORDER BY Rank ASC` |
| **Open issues** | All non-Done issues by most recently updated | `project = "ABC" AND statusCategory != Done ORDER BY updated DESC` |

### Preview, import, refresh, and switch

1. Click **Load** to save the board source and preview matching issues. Non-imported rows are pre-selected; issues already on the board appear disabled with an **On board** badge.
2. Click **Load more** for additional pages, then **Import N tickets** (or **Import 1 ticket**) to add selected issues to Backlog with deterministic acceptance criteria ([D30](decisions.md#d30-deterministic-acceptance-criteria-extraction-and-stable-ids)), version history, and opt-in Ticket Watcher ([D23](decisions.md#d23-ticket-watcher-and-auto-update-guardrails)).
3. Switch between **Active sprint**, **Backlog**, and **Open issues** in place, click **Refresh** to reload, or click **Change** to pick another project or link.

## Limitation and custom JQL search

> [!NOTE]
> **Board source** approximates a board by project and sprint — it does not read a Jira board's saved filter or quick filters.

For custom queries (labels, components, or multiple projects), expand **Advanced: search with JQL**, enter JQL (for example `project = "ABC" AND labels = "backend" AND statusCategory != Done ORDER BY updated DESC`), click **Search**, and import selected issues.

## Empty Backlog shortcut

When your KanbanShift **Backlog** is empty and Jira is connected, click **Load tickets from a Jira board** inside the empty column to jump directly to **Board source**.
