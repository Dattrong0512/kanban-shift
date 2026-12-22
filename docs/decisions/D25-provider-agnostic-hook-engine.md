# D25. Provider-agnostic Hook Engine

[Back to the decision index](../decisions.md)

Lifecycle hooks run inside KanbanShift across 14 workflow events independently of any provider's native hook system, ordered Global then Repository (project hooks override or disable global hooks of the same name). SQLite is the source of truth: repository `.kanbanshift/hooks.json` files are treated only as reviewable suggestions, and trust is bound to the SHA-256 hash of both the inline command definition and any referenced script so any edit immediately revokes trust. Hooks run under the Windows Job Object Process Manager with a scrubbed environment, D15 command restrictions, redacted logs, and blocking allowed only on `Before*` events.
