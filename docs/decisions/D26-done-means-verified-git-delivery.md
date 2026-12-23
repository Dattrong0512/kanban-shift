# D26. Done means verified; Git delivery is always user-initiated

[Back to the decision index](../decisions.md)

A ticket reaches Done when Testing and Final Code Review pass on the current workspace fingerprint — Done never implies automatic commit, push, or merge. Commit, push/publish, merge, and worktree removal are always triggered explicitly by the user in the Changes or Overview UI, honoring repository pre-commit hooks and blocking force-pushes or commits during active steps. Done cards independently track Git delivery state (`Uncommitted`, `Committed`, `Pushed`) by watching workspace files and shared Git refs, including commits or pushes made from an external terminal.

Git Changes uses a server-issued checkout ID. The active checkout determines status, file changes, staging and delivery. Opening another worktree leaves ticket chat and its agent in the original workspace. Main opens the configured base checkout. Track sets an existing upstream. Pull uses fast-forward only. Sync fetches and previews the upstream, then rechecks the tips on confirmation. Update from base remains a separate operation.

Quick merge targets the checkout holding the ticket base. A clean verified fast-forward needs one user action. Other merges require confirmation. Reject a changed source or destination and never push or clean up as a side effect. Removing a worktree keeps its branch unless the user explicitly requests safe deletion of a merged branch.
