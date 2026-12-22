# D13. Jira and Confluence via Atlassian Remote MCP

[Back to the decision index](../decisions.md)

Credential Manager is shared across data directories. On startup, remove orphaned Jira credentials only when the current database recorded ownership and no connection remains. Legacy credentials with unknown ownership are preserved.

KanbanShift connects directly to the official Atlassian Remote MCP Server (`https://mcp.atlassian.com/v2/mcp`) over Streamable HTTP using the C# MCP SDK with OAuth 2.1 (DCR + PKCE) or an API token stored in Windows Credential Manager. Access is strictly read-only — KanbanShift never writes comments, transitions, or edits to Jira or Confluence. The backend calls MCP tools directly for import, refresh, and Ticket Watcher using `evidence` views and a shared rate-limit token bucket (no parallel REST adapter and no Python/Node sidecar).
