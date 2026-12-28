# D25. Provider-agnostic Hook Engine

[Back to the decision index](../decisions.md)

Lifecycle hooks run inside KanbanShift across 16 workflow events independently of any provider's native hook system, ordered Global then Repository (project hooks override or disable global hooks of the same name). SQLite is the source of truth: repository `.kanbanshift/hooks.json` files are treated only as reviewable suggestions, and trust is bound to the SHA-256 hash of both the inline command definition and any referenced script so any edit immediately revokes trust. Hooks run under the Windows Job Object Process Manager with a scrubbed environment, D15 command restrictions, redacted logs, and blocking allowed only on `Before*` events.

One rule in Settings can select several steps. Selection uses the existing normalized comma-separated step field. A wildcard applies to all applicable steps. Matching is exact per token. Global and project rules use the same controls.

`BeforeStepStart` runs once for a step attempt. Two additional Implement events are opt-in. `BeforeWorkerWorktree` fires after preparing a fresh worker checkout and before starting its first session. `BeforeWorkerSession` fires before each worker session including a continuation after clarification. Both use the worker checkout. A failed blocking command stops that worker and blocks integration after the other workers settle. Neither event runs for independent reviewers or the Lead.
