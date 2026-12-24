# D36. Browser QA started by the user

[Back to the decision index](../decisions.md)

**What it is.** The user presses **Run QA**. An agent tests the ticket's app like a user, criterion by criterion, and reports bugs with steps and screenshots. A bug can be sent to the coding agent. QA never starts by itself and never changes the Done gate. Repeatable browser tests stay Playwright Test commands (D10).

**The host drives the browser.** The agent gets no shell and no edit tools. It calls `qa_*` tools of the `kanbanshift` MCP server (D14). Each tool runs one fixed command of the user's own Playwright CLI, and the host checks every argument. Only sessions of a QA step see these tools. There is no tool for scripts, uploads, cookies or storage.

**Isolation.** Only one loopback address can be opened. KanbanShift proves this on every run before it opens the app, and does not start when another port can be reached. The browser has an empty profile. The app and the browser run in Job Objects and end with the run (D9). The start command needs the user's approval and passes the built-in deny rules (D15). The run holds the workspace lease (D17).

**Provider.** Claude Code only. Codex can run commands in its sandbox without asking, and the read-only mode of Gemini CLI is not confirmed with these tools.

**Result.** Without a final report from the agent the run is incomplete. It is never shown as "No bugs found".
