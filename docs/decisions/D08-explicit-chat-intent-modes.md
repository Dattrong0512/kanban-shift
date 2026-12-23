# D8. Explicit chat intent modes

[Back to the decision index](../decisions.md)

The chat composer uses explicit modes instead of an implicit LLM intent classifier: **Ask** (read-only, never mutates workflow state), **Change code** (moves to or steers Implement), and **Change scope** (moves back to Plan → Plan Review). Ask mode enforces read-only at the CLI tool/sandbox layer (never Claude Code's plan mode, which can write plan files outside the workspace) and relies on workspace fingerprints as a backstop. Answers produced in Ask mode can be promoted to a code change only via an explicit confirmed action.

Switching the chat to another provider always asks first. **Switch** stops the current session; the next message starts one with the new provider and, unless the user turns it off, a summary of the conversation. Returning to a provider asks again and resumes its earlier CLI conversation with a summary of what happened since. The summary is built locally from redacted messages and changed file names, without an AI call, and is wrapped as untrusted data. Changing the model within one provider, or between Ask and Change code, keeps the conversation without asking.

A chat message is never re-sent to another provider automatically. On a rate limit or expired sign-in the chat shows the reason and offers the switch. Workflow steps keep their own agent.

While planning, chat defaults to Ask. Follow-ups queued in the current view wait until planning pauses. They never count as decisions. A changed revision returns pending text to the draft. Only the review form can submit the answer and its implementation grant.
