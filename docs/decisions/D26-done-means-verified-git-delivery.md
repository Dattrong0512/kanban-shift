# D26. Done means verified; Git delivery is always user-initiated

[Back to the decision index](../decisions.md)

A ticket reaches Done when Testing and Final Code Review pass on the current workspace fingerprint — Done never implies automatic commit, push, or merge. Commit, push/publish, merge, and worktree removal are always triggered explicitly by the user in the Changes or Overview UI, honoring repository pre-commit hooks and blocking force-pushes or commits during active steps. Done cards independently track Git delivery state (`Uncommitted`, `Committed`, `Pushed`) by watching workspace files and shared Git refs, including commits or pushes made from an external terminal.

Git Changes uses a server-issued checkout ID. The active checkout determines status, file changes, staging and delivery. Opening another worktree leaves ticket chat and its agent in the original workspace. Main opens the configured base checkout. The Git panel shows two pairs of numbers, against the upstream and against the base, and one main button for the next step.

| Action | Does |
|---|---|
| **Publish branch** | Creates the branch on the chosen remote and follows it |
| **Track existing branch** | Fetches, shows ahead and behind, then only sets the upstream. No push, no change of files |
| **Change upstream**, **Stop tracking** | Follows another remote branch or none |
| **Sync** | Against the upstream of this branch: fetch, bring its commits, push. With commits on both sides it shows a preview first and checks the tips again |
| **Update from base** | Merges the base into the branch, on this computer only. Never pushes |

Pull uses fast-forward only. When the upstream was deleted, the panel says **Upstream gone** and offers to publish again or to change it.

The selected checkout is the target for Merge into. A preview compares committed tips and binds both branch names and both commit IDs. Confirmation rechecks them and refuses stale tips, dirty targets and conflicts. Merging never pushes. The local Git setting `kanbanshift.allowLocalMerge` gates local branch merges, also for conflict resolution. It is a user preference, not authorization. Updating a ticket from its tracked base stays available. A comparison with a sibling ticket never starts a merge on behalf of the agent. Removing a worktree keeps its branch unless the user explicitly requests safe deletion of a merged branch.

Starting conflict resolution is a separate explicit action on a clean target. Git records the pending operation in the worktree's `MERGE_HEAD`, which is read again after restart. The user edits the files or asks the ticket's agent to edit them through the normal workflow safeguards. Only the user stages, continues, aborts, commits and pushes. Continue checks the pending source and staged files before committing. Abort asks before it discards resolutions. A conflicted file can be staged only without conflict markers. Commits refuse unmerged index entries and newly staged conflict markers.

**Create pull request** (merge request on GitLab) runs steps that the user starts with one button and sees one by one: commit the open changes with the shown message, track or publish the branch, fetch and compare, push, upload images, create. A failed step stops the rest, and Retry goes on from there. A branch that is behind or has diverged stops with a link to the update and merge functions; nothing is ever force-pushed. Requests go through the user's own `gh` for GitHub.com or `glab` for GitLab, also self-hosted. KanbanShift never asks for a token. The target repository comes from the remote, and only `https` links of that host reach the browser.

Images in the description are added by the user, from files or from the ticket's evidence. GitLab stores them as project uploads. GitHub has no such API, so they go to the separate branch `kanbanshift-assets` of the same repository, without touching the ticket branch or the worktree. The form says before the upload who can see them.

The page of the request follows its provider and shows description, commits, reviews, checks or pipelines and files. It is stored per ticket and branch and refreshes every 20 seconds while checks run, otherwise every 60 seconds with backoff on errors. KanbanShift never approves a remote request.

**Actions on the request.** The user can edit title, description, reviewers and draft state, close and reopen it, answer and resolve review threads, read the log of a failed check and run failed checks again. **Fix with AI** hands a thread or a log to the agent. Secrets are removed from the log, the agent changes files only on this computer, and the user sends every answer and push.

**Merge** is a click of the user, with the methods the repository allows. The app reads everything again at that moment and needs all of it:
- The head of the request is the commit on the screen, and checks and approvals belong to it.
- Enough approvals and no open request for changes.
- Required checks passed, no conflict, no draft, required threads resolved, and the branch is up to date where the repository asks for it.

The command carries the commit, so the host refuses it when a new one arrives (`--match-head-commit`, `--sha`). What cannot be read shows **Unknown** and locks the button. A repository with a merge queue only gets a link, because `gh` would turn on auto-merge. There is no auto-merge and no administrator bypass. After a merge the app offers to clean up and removes nothing by itself.

Branch selection uses the selected checkout. Select an existing checkout when a branch is already open elsewhere. Creating a branch keeps local edits. Switching to another branch requires a clean checkout. Stash only on explicit request, including untracked files. Apply a listed stash by commit ID to a clean checkout and keep the stash. Amend requires the reviewed HEAD and a separate push action. Briefly retry stage and unstage on index contention.

Never delete a Git lock automatically. When `index.lock` blocks a command, show the age of the lock. Remove it only after the user confirms, only for the selected checkout (a linked worktree has its own lock), only when it is older than 60 seconds, and only when Windows opens it exclusively, because a running Git keeps its handle open. A commit hook can run while the lock is closed, so the confirmation asks the user to check for running Git commands.

A Git command that writes the index, files or refs is not stopped when the browser disconnects, and the host waits for it on shutdown. A killed write leaves a stale lock. Reads stay cancellable, and every command keeps its timeout.

Status lists only files with a content, mode or type change. Git status also reports a file when only its recorded size differs, for example after a rewrite with other line endings. Such a file is not a change: the user's next switch, merge, pull, revert, stash apply or worktree removal refreshes the index first, so Git does not refuse it. When a picked file has no diff, read the diffs once more and then say why.

**Undo** is a user action with a confirmation that names the files and the checkout. It is never automatic and never available to agents (D15). It needs no lease, because it only writes files, as an editor does: it works while an agent runs or a terminal is open, and the confirmation says that the agent can write the files again. Under **Changes**, tracked files are restored from the index, so staged changes stay. Under **Staged changes** and in a diff, the file goes back to the last commit. New files move to the Windows Recycle Bin and are never deleted permanently; a file that cannot be recycled stays and is reported. The server reads the status again and refuses the whole request, before it touches anything, when a path is not changed, conflicted, ignored, a submodule, a nested repository, a link or outside the checkout.

**Editing in a diff** writes one existing UTF-8 text file of the shown checkout. Like Undo, it is a user action that needs no lease. The request holds the text the user started from. If the file on disk is different by now, nothing is written, so the work of an agent or editor is never lost, and the user keeps the edit. The file keeps its line endings and byte order mark. Files of Git itself, links, nested repositories, files outside the checkout and files over 2 MB are refused.

**Skipping steps is the user's choice.** A move to a later column asks once and names the steps it skips. The ticket records them (`skipped_steps`), and running a step clears its mark. Agents never skip. A ticket that skipped Testing or Code Review can be Done, but it shows **Not verified** everywhere and its files are not kept as a verified state. Implement cannot be a target without a plan, and a plan that waits for approval must be approved or replaced first.
