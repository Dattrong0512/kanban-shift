# D24. Two-channel context injection without workspace files

[Back to the decision index](../decisions.md)

Agents receive context through two channels: (1) a concise step brief containing trusted KanbanShift rules plus untrusted Jira/plan/feedback/memory data and a bounded skill catalog (name, version, and single-line description within 1,500 characters) wrapped in neutralized `<<<UNTRUSTED ... UNTRUSTED>>>` delimiters (with delta-only follow-ups on compatible same-revision resumes), and (2) read-only on-demand MCP Proxy tools (`kanbanshift_get_ticket_context`, `kanbanshift_get_plan`, `kanbanshift_get_findings`, `kanbanshift_get_test_output`, `kanbanshift_get_shared_context`, `kanbanshift_search_memory`, `kanbanshift_get_skill`, plus allowlisted Jira/Confluence tools). KanbanShift never writes context files (`.claude/skills/`, `AGENTS.md`, `CONTEXT.md`) into the repository workspace so diffs and fingerprints remain clean.
