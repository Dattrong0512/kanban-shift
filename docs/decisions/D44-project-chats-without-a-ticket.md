# D44. Project chats without a ticket

[Back to the decision index](../decisions.md)

A user can chat with one agent in a project before Jira is connected and before a ticket exists. The chat is an ordinary session (D18) whose `ticket_id` is empty. The app never makes a hidden ticket for it, and it starts no workflow and no team (D38).

**Place.** The id of the project decides the folder: the chat works in the project's own folder, never in a worktree. Names decide nothing, because two folders can share one. A write chat takes the same workspace lease as every other writer (D17).

**One at a time.** A project has at most one active chat without a ticket. A new one ends the chat that only waits for the user (`replaced_by_new_chat`). While an agent works, another chat of the project is refused with `project_busy`. Chats of tickets do not count, and the other way round.

**Going on later.** A message to an ended or interrupted chat continues the same session, the same conversation of the CLI and the same folder. If the CLI lost the conversation, a new one starts with a summary of this chat only. Nothing resumes by itself (D9).

**Access.** Every action exists below `/api/projects/{projectId}/sessions/{sessionId}`. A chat of another project, a session of a ticket and a removed project all answer `not_found`. Live events go only to the group of the project. Removing a project stops its chat.

The older routes below `/api/sessions/{sessionId}` find any session by its id, also a project chat, and check no project. The view of a project uses the routes that name the project.

**Shared terminal.** When **Chat in the terminal** is on (D42) and the terminal daemon is available, project chats of Claude Code and Codex run in one shared terminal session whose `ticket_id` is empty and `chat_session_id` equals the session id (migration `0072_project_terminals.sql`). The chat works only in the project's own folder; ticket terminals cannot resume a project chat, and `hand-back` is rejected on chat terminals. Ended or interrupted project chat terminals remain visible under `/api/projects/{projectId}/terminals` so the view can reattach to live processes or show interrupted recovery without auto-resuming. Gemini CLI and Antigravity CLI keep the structured connection (ACP).

**Not there yet.** A project chat has no checkpoints, and approvals are given once or for the project.
