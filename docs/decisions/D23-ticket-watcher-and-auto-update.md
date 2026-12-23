# D23. Ticket Watcher and Auto Update guardrails

[Back to the decision index](../decisions.md)

Ticket Watcher is opt-in. Off disables polling. Manual imports Jira requirements and shows a persistent notification. A pending version invalidates stale evidence but does not edit files. Apply update accepts the newest version in one revision. A running step can finish before the workflow pauses.

Existing Auto update through Plan Review tickets retain the 15-minute delay and require approval. Auto change code is a separate opt-in per ticket. It applies eligible updates on detection, reviews the revised plan and allows implementation once for that ticket version and revision. Turning it off revokes pending automatic write permission. Check account availability, workspace ownership, conflicts, unresolved questions and the daily quota before starting. Check the branch, content, lease and policy again before writing. A shared branch must be clean. A dedicated worktree may retain unchanged unstaged content from its last verification. Never stash, discard, commit, push, merge or remove a worktree automatically.

The watcher polls in batches per Jira site. A lookback and content hash deduplicate updates. Only a changed requirement version can trigger a run. Local file edits follow D7.
