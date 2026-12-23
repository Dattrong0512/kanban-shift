# D26. Done means verified; Git delivery is always user-initiated

[Back to the decision index](../decisions.md)

A ticket reaches Done when Testing and Final Code Review pass on the current workspace fingerprint — Done never implies automatic commit, push, or merge. Commit, push/publish, merge, and worktree removal are always triggered explicitly by the user in the Changes or Overview UI, honoring repository pre-commit hooks and blocking force-pushes or commits during active steps. Done cards independently track Git delivery state (`Uncommitted`, `Committed`, `Pushed`) by watching workspace files and shared Git refs, including commits or pushes made from an external terminal.

Git Changes uses a server-issued checkout ID. The active checkout determines status, file changes, staging and delivery. Opening another worktree leaves ticket chat and its agent in the original workspace. Main opens the configured base checkout. Track sets an existing upstream. Pull uses fast-forward only. Sync fetches and previews the upstream, then rechecks the tips on confirmation. Update from base remains a separate operation.

Quick merge targets the checkout holding the ticket base. A clean verified fast-forward needs one user action. Other merges require confirmation. Reject a changed source or destination and never push or clean up as a side effect. Removing a worktree keeps its branch unless the user explicitly requests safe deletion of a merged branch.

Branch selection uses the selected checkout. Select an existing checkout when a branch is already open elsewhere. Creating a branch keeps local edits. Switching to another branch requires a clean checkout. Stash only on explicit request, including untracked files. Apply a listed stash by commit ID to a clean checkout and keep the stash. Amend requires the reviewed HEAD and a separate push action. Briefly retry stage and unstage on index contention.

Never delete a Git lock automatically. When `index.lock` blocks a command, show the age of the lock. Remove it only after the user confirms, only for the selected checkout (a linked worktree has its own lock), only when it is older than 60 seconds, and only when Windows opens it exclusively, because a running Git keeps its handle open. A commit hook can run while the lock is closed, so the confirmation asks the user to check for running Git commands.

A Git command that writes the index, files or refs is not stopped when the browser disconnects, and the host waits for it on shutdown. A killed write leaves a stale lock. Reads stay cancellable, and every command keeps its timeout.

Status lists only files with a content, mode or type change. Git status also reports a file when only its recorded size differs, for example after a rewrite with other line endings. Such a file is not a change: the user's next switch, merge, pull, revert, stash apply or worktree removal refreshes the index first, so Git does not refuse it. When a picked file has no diff, read the diffs once more and then say why.

Discard is a user action with a confirmation that names the files and the checkout. It is never automatic and never available to agents (D15). It needs the same lease as other actions that change files, but no clean checkout. Tracked files are restored from the index, so staged changes stay. New files move to the Windows Recycle Bin and are never deleted permanently; a file that cannot be recycled stays and is reported. The server reads the status again and refuses the whole request when a path is not an unstaged or new file: staged, conflicted, ignored, submodule, nested repository, link or outside the checkout.
