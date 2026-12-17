# Jira integration and board source

KanbanShift focuses exclusively on turning Jira tickets into verified code ([D28](decisions.md#d28-jira-only-tickets)). All Jira and Confluence reads go through the official Atlassian Remote MCP Server (`https://mcp.atlassian.com/v2/mcp`) with strict read-only enforcement ([D13](decisions.md#d13-jira-and-confluence-via-atlassian-remote-mcp)): KanbanShift never posts comments, transitions statuses, or edits issues in Jira.

## Connecting to Jira

Open **Jira** in the sidebar and connect your Atlassian account in the **Atlassian connection** card:

- **Connect with Atlassian (OAuth 2.1)**: signs in through your browser using OAuth 2.1 with automatic token refresh.
- **Use an API token**: enter your Atlassian account email, API token, and optional site hostname (for example `your-site.atlassian.net`).

Credentials are stored in Windows Credential Manager, redacted from logs, and never exposed to coding agents — agents only read Jira through KanbanShift's read-only MCP Proxy ([D14](decisions.md#d14-read-only-kanbanshift-mcp-proxy-for-agents)). After signing in, choose your Atlassian site from the **Site** selector if your account has access to more than one site.

## Loading tickets from a board source

Once a KanbanShift project is open and Jira is connected, the **Board source** card on the **Jira** page lets you choose a Jira project and sprint view without writing JQL. One saved board source (project key, view, and optional link) is stored per KanbanShift project.

### Choose a Jira project

- **Searchable project picker**: KanbanShift lists visible projects on your connected Jira site using the read-only Atlassian MCP operation `executeRead` (`getVisibleJiraProjects`), which runs only on the KanbanShift backend and is never exposed to agents. Use the **Filter projects by key or name…** input to narrow the list and select your project (for example `ABC`).
- **Automatic fallback**: if your Atlassian MCP connection does not support listing visible projects (or returns an empty list), the card automatically switches to a **Jira project key** field where you can type the key directly (2 to 20 uppercase letters, digits, or underscores starting with a letter, such as `ABC`) or resolve it from a pasted link.

### Paste a Jira board or issue link

Instead of picking a project manually, paste a URL from your connected Jira site into **Paste a board or issue link** and click **Resolve link** (or press `Enter`), or click **Load** directly to resolve and load in one step.

Supported URL path formats (all examples assume your connected site is `https://your-site.atlassian.net`):

| Format | Example |
| --- | --- |
| Company-managed software board (`/jira/software/c/projects/<KEY>/boards/<N>`) | `https://your-site.atlassian.net/jira/software/c/projects/ABC/boards/12` |
| Software board (`/jira/software/projects/<KEY>/boards/<N>`) | `https://your-site.atlassian.net/jira/software/projects/ABC/boards/12` |
| Jira Core / Work Management project (`/jira/core/projects/<KEY>/...`) | `https://your-site.atlassian.net/jira/core/projects/ABC/board` |
| Issue link (`/browse/<KEY>-<NUM>`) | `https://your-site.atlassian.net/browse/ABC-123` |
| Project link (`/projects/<KEY>`) | `https://your-site.atlassian.net/projects/ABC` |

**Site host isolation:** KanbanShift checks that the pasted link matches the exact host and port of your connected Atlassian site both locally in the browser and again on the local server. Links pointing to a different Jira site are rejected immediately without sending any request upstream to Atlassian.

### Board views and server-built JQL

Choose one of three views in the segmented control. KanbanShift validates the project key strictly and constructs the JQL query on the server:

| View | What it shows | Server-built JQL (for project `ABC`) |
| --- | --- | --- |
| **Active sprint** | Issues in currently open sprints for the project, ordered by board rank | `project = "ABC" AND sprint in openSprints() ORDER BY Rank ASC` |
| **Backlog** | Unassigned-sprint or future-sprint issues that are not Done, ordered by rank | `project = "ABC" AND (sprint is EMPTY OR sprint in futureSprints()) AND statusCategory != Done ORDER BY Rank ASC` |
| **Open issues** | All non-Done issues in the project, ordered by most recently updated | `project = "ABC" AND statusCategory != Done ORDER BY updated DESC` |

### Preview, import, refresh, and switch

1. Click **Load** to save the project and view and preview matching Jira issues.
2. Non-imported issues are **pre-selected** automatically; untick any rows you do not want to import.
3. Issues already present on your KanbanShift board appear disabled with an **On board** badge so you do not duplicate them.
4. Click **Load more** to fetch additional pages; newly loaded non-imported rows are pre-selected as well.
5. Click **Import N tickets** (or **Import 1 ticket**) to bring the selected issues into KanbanShift's **Backlog**. Imports use the standard KanbanShift import pipeline, preserving deterministic acceptance criteria extraction ([D30](decisions.md#d30-deterministic-acceptance-criteria-extraction-and-stable-ids)), ticket version history, and opt-in Ticket Watcher tracking ([D23](decisions.md#d23-ticket-watcher-and-auto-update-guardrails)).
6. After saving a board source, the header displays `<KEY> · <View>` (for example `ABC · Active sprint`). Switch between **Active sprint**, **Backlog**, and **Open issues** in place, click **Refresh** to reload the current view, or click **Change** to pick a different project or link.

## Limitation and custom JQL search

> [!NOTE]
> **Board source** is a JQL approximation by Jira project and sprint — it **does not** read or apply the Jira board's own saved filter or custom quick filters. If your Jira board spans multiple projects, filters by component/label, or uses custom JQL, the preview may differ from what you see in Jira.

For custom queries, expand **Advanced: search with JQL** below the **Board source** card on the **Jira** page, enter any JQL query (for example `project = "ABC" AND labels = "backend" AND statusCategory != Done ORDER BY updated DESC`), click **Search**, and select issues to import to Backlog.

## Empty Backlog shortcut

When your KanbanShift **Backlog** column has no tickets and Jira is connected, an inline **Load tickets from a Jira board** button appears inside the empty Backlog column. Click it to jump straight to the **Board source** card on the **Jira** page.
