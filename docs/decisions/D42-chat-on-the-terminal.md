# D42. Chat and Terminal show the same CLI

[Back to the decision index](../decisions.md)

The chat of a ticket and its **Terminal** view belong to one process of Claude Code or Codex. A change of view starts nothing. Workflow steps stay structured (D4), because their gates need exact JSON.

**Open terminal** brings up Chat and Terminal together in the current ticket. If the chat already has a running CLI, the terminal shows that process. **Logs** is a separate tab for workflow outcomes, including structured output errors, and saved agent session events (D33).

**Sending.** A message is pasted into the terminal and Enter follows, only when the CLI is known to wait for a prompt. Otherwise the message waits. A start-up question, an update offer or a trust dialog is never answered by the app: the chat shows **Answer in terminal**.

**Reading.** Live events give a draft, and the transcript of the CLI replaces it, so no text shows twice or gets lost.

| CLI | Live | Final |
|---|---|---|
| Claude Code | Its `MessageDisplay` hook, line by line | Transcript |
| Codex | Its app server, shared with the terminal | Rollout file |

The hooks answer within a short time limit, so a CLI never hangs when the backend is gone. Approvals of Claude Code can be answered in the chat.

Antigravity CLI and Gemini CLI keep the structured chat (ACP): Antigravity has no way yet to tell the app about an approval in its terminal. The setting **Chat in the terminal** turns the shared chat off.
