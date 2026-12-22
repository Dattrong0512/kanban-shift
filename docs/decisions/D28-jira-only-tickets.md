# D28. Jira-only tickets

[Back to the decision index](../decisions.md)

KanbanShift focuses exclusively on turning Jira tickets into verified code via Atlassian Remote MCP and does not implement a standalone local ticket tracker. `IIssueTrackerAdapter` defines a clean boundary for future trackers (such as GitHub Issues or Linear), while automated tests and demo media use `FakeAtlassianMcp`.
