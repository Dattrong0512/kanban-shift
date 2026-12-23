# D8. Explicit chat intent modes

[Back to the decision index](../decisions.md)

The chat composer uses explicit modes instead of an implicit LLM intent classifier: **Ask** (read-only, never mutates workflow state), **Change code** (moves to or steers Implement), and **Change scope** (moves back to Plan → Plan Review). Ask mode enforces read-only at the CLI tool/sandbox layer (never Claude Code's plan mode, which can write plan files outside the workspace) and relies on workspace fingerprints as a backstop. Answers produced in Ask mode can be promoted to a code change only via an explicit confirmed action.

Switching the chat to another provider always asks first. **Switch** stops the current session; the next message starts one with the new provider and, unless the user turns it off, a summary of the conversation. Returning to a provider asks again and resumes its earlier CLI conversation with a summary of what happened since. The summary is built locally from redacted messages and changed file names, without an AI call, and is wrapped as untrusted data. Changing the model within one provider, or between Ask and Change code, keeps the conversation without asking.

**Auto-compact at** is one saved setting for the chats of all tickets (`auto_compact_at_tokens` in `app_settings`): Default, or one of twelve sizes from 100K to 1M up to the model's context window. The list marks the sizes that are already reached. With a size set, two things happen:

- **When the user sends a message** and the last known context size has reached it, the message starts a new conversation with the local summary, and the chat keeps a notice that says so. This works for every provider. It never happens during a turn, while messages are queued, in a workflow step, or when the size is unknown. A conversation that was already that large after its first turn following an automatic compaction is not compacted again.
- **During a turn** the CLI compacts by itself where its documentation describes a setting: Claude Code gets [`CLAUDE_CODE_AUTO_COMPACT_WINDOW`](https://code.claude.com/docs/en/model-config#set-the-auto-compact-window) and Codex gets [`model_auto_compact_token_limit`](https://developers.openai.com/codex/config-reference). Gemini CLI gets nothing. The CLI reads the value when it starts, so a change reaches a running chat process at its next start. Workflow steps and terminals keep the CLI's default.

A chat message is never re-sent to another provider automatically. On a rate limit or expired sign-in the chat shows the reason and offers the switch. Workflow steps keep their own agent.

**A message can be sent at any time.** While a chat turn runs, the message goes to the agent at once. While a workflow step runs, **Change code** (and in planning also **Ask**) sends the message into that step, and the chat shows it with the name of the step. A CLI that accepts input during a turn gets it in the same turn; otherwise the turn is interrupted and continues with the message. The step keeps its permissions and its result format. When the step has just finished, nothing is lost: the text goes back to the composer. **Ask** outside planning stays a separate read-only chat next to the step.

While planning, chat defaults to Ask. Messages never count as decisions. A changed revision returns pending text to the draft. Only the review form can submit the answer and its implementation grant.
