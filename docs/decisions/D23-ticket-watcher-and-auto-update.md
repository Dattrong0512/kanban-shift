# D23. Ticket Watcher and Auto Update guardrails

[Back to the decision index](../decisions.md)

Ticket Watcher is opt-in per ticket (`Disabled` by default, with `Notify Only` and `Auto Update` modes) and polls Jira in batches per site using a 1-minute lookback JQL watermark deduplicated by imported content hash (because Jira `updated` timestamps have minute precision). Changes are classified deterministically by field without an LLM: metadata updates the snapshot only, description/AC changes trigger requirement updates, and comments count only from allowlisted authors or `[REQ]` markers. Auto Update applies a 15-minute debounce and daily run cap, waits for idle workspaces, and always stops at `AwaitingUser` after Plan Review until the user clicks Approve & Implement.
