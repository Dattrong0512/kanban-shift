---
name: handoff
description: Write a self-contained handoff brief so another agent (Codex, Claude, a new session) can continue a task. Use when the user asks to hand work to another agent or session.
---

# Handoff brief

Write the brief to `docs/plans/<short-task-name>.md` (tracked, survives `tools/clean.ps1`). Never put it in `.artifacts/`.

Sections, in English, short:

1. **Goal** — what done looks like, in one or two sentences.
2. **Context** — branch, relevant decisions (`Dn`), key files with paths.
3. **State** — what is finished, what is in progress, what was tried and failed.
4. **Next steps** — ordered, each small enough to verify.
5. **Rules** — point to `AGENTS.md`. Restate the permission level for this task: local edits only, or allowed to commit / open a PR.
6. **Verify** — the exact `tools/verify.ps1` scope to run and what must pass.

Delete the file when the task lands. Move lasting choices into `docs/decisions.md`.
