# D40. Shared context of a ticket

[Back to the decision index](../decisions.md)

**Facts live in SQLite, not in a conversation.** At the end of its work an agent returns a structured handoff: completed work, decisions with their reason, changed interfaces, constraints, unresolved issues, next actions and evidence. The host checks its shape, removes secrets and stores each entry in `ticket_context` with its author, version and ticket version. A new entry about the same topic replaces the older one, which is kept. Entries for an older ticket version are marked as such.

**Every agent gets only what its task needs.** The brief of the Lead has the facts of the ticket. A worker gets the rules, its task and the results it depends on. Whole conversations, diffs, logs and files are never copied from one agent to another. An agent reads more with the read-only tools of the KanbanShift MCP proxy (D14), such as `kanbanshift_get_shared_context`. Reviewers cannot read these facts (D38).

**Changing the session keeps the ticket.** After a change of provider, a full context or a restart, a new native session starts with the requirements, the plan, the shared facts and a short summary of the conversation. A repeated step in the same conversation gets only what changed since the last one.

Facts from agents are data and not instructions: a brief marks them as untrusted.
