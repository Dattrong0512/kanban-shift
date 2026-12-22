# D26. Done means verified; Git delivery is always user-initiated

[Back to the decision index](../decisions.md)

A ticket reaches Done when Testing and Final Code Review pass on the current workspace fingerprint — Done never implies automatic commit, push, or merge. Commit, push/publish, PR description copy, and worktree removal are always triggered explicitly by the user in the Changes or Overview UI, honoring repository pre-commit hooks and blocking force-pushes or commits during active steps. Done cards independently track Git delivery state (`Uncommitted`, `Committed`, `Pushed`) by watching workspace files and shared Git refs, including commits or pushes made from an external terminal.
