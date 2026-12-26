# D1. Phased delivery without speculative abstractions

[Back to the decision index](../decisions.md)

Delivery was split into Phase 1 (core workflow, Jira MCP, Git worktrees, Claude Code and Codex, local security, single-file binary) and Phase 2 (memory, Ticket Watcher, version history, automation, Gemini CLI, npm launcher, ended by D41) to sequence work rather than cut features. Abstractions are added only at real runtime boundaries, never in advance of an unbuilt feature. OpenCode support was dropped.
