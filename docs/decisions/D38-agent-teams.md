# D38. Agent teams for Implement and Code Review

[Back to the decision index](../decisions.md)

**One agent is the default.** Implementation and Code Review each work with a single agent or a team, set independently. A team is one Lead and up to ten workers (two by default, without the Lead). A project keeps default agents with their provider, model and effort (Settings → AI agent), and a ticket can have its own. The choices of a ticket never change defaults that the user saved. The team of a step can change until that step starts.

**Who picks the workers.** In **Auto** the Lead picks how many workers it needs, and the provider, model, effort and task of each, within the maximum. It can also do the work alone. In **Manual** the user lists the workers and the Lead only assigns tasks to them. The list has every provider that is ready: Claude Code, Codex, and Antigravity or Gemini CLI. The host checks every choice against the providers that are signed in, their models and effort levels, and the concurrency limits. It never replaces a model silently.

**The Lead owns the plan.** The host routes optional notes between active implementation workers in one run.
- The Lead divides the approved plan into tasks with an owner, paths and dependencies. The host checks the division: known criteria, no cycles, no path with two owners at a time.
- Each worker has its own session and its own worktree from the same snapshot of the ticket workspace. Independent tasks run in parallel. A dependent task starts from the combined work of the tasks it needs.
- A worker can ask at most two questions. The Lead answers, and the answer becomes a shared decision (D40).
- The host brings the work into the ticket workspace. Conflicts go to the Lead, which also finishes the step in its own conversation.
- A failed worker gets one more try in a clean worktree. The results of the others stay. Its worktree is removed after the work is integrated.
- Rework goes to the Lead alone. Testing runs only on the integrated code.
- The team holds the workspace lease (D17) for the whole run. The commits that carry the work between worktrees are internal and never reach the ticket branch.

**Code Review is independent.** The Lead reviewer divides the scope. Reviewers run in parallel, read-only, in the ticket workspace on one fingerprint, each in a fresh session. They do not see the conversation of the author, the shared facts of the implementation or the conclusions of each other. After the parts, a pass over the whole change looks at contracts and dependencies between files. The Lead reviewer combines the findings and keeps their sources and contradictions.

**The host decides.** A blocking finding stays even when the Lead reviewer rejects it; the user then gets a yes or no question. A reviewer that fails twice blocks the step. Retry runs only the missing reviews. A failure, a timeout or an invalid answer is never an approval.

**Optional worker notes.** The host provides `get_team_status`, `send_message` (numeric worker position and a short body), and `get_messages` (an optional sequence cursor). The host resolves identity from a live session. Only a different running worker in the same step run and ticket can be addressed. The write checks both rows and the running step in one transaction. An attempt can send up to eight notes, at most three per destination, with a limit of 800 characters each. Duplicate bodies to the same recipient are suppressed. A closed session loses access. Each retry has a separate inbox.

Notes are untrusted data. A worker can check for notes while working and before returning. No process is interrupted or resumed by a note. A note may go unread, so keep dependencies in the task graph and route decisions through the existing structured Lead clarification. Reviewers have no inbox. Migration 0071 stores redacted notes in SQLite and deletes them when either participant row is deleted.
