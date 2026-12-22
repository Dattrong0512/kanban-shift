# D8. Explicit chat intent modes

[Back to the decision index](../decisions.md)

The chat composer uses explicit modes instead of an implicit LLM intent classifier: **Ask** (read-only, never mutates workflow state), **Change code** (moves to or steers Implement), and **Change scope** (moves back to Plan → Plan Review). Ask mode enforces read-only at the CLI tool/sandbox layer (never Claude Code's plan mode, which can write plan files outside the workspace) and relies on workspace fingerprints as a backstop. Answers produced in Ask mode can be promoted to a code change only via an explicit confirmed action.
