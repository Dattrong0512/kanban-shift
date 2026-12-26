# D38. Agent teams for Implement and Code Review

[Back to the decision index](../decisions.md)

**One agent is the default.** Implementation and Code Review each work with a single agent or a team, set independently. A team is one Lead and up to ten workers (two by default, without the Lead). A project keeps default agents with their provider, model and effort (Settings → AI agent), and a ticket can have its own. The choices of a ticket never change defaults that the user saved. The team of a step can change until that step starts.

**Who picks the workers.** In **Auto** the Lead picks how many workers it needs, and the provider, model, effort and task of each, within the maximum. It can also do the work alone. In **Manual** the user lists the workers and the Lead only assigns tasks to them. The list has every provider that is ready: Claude Code, Codex, and Antigravity or Gemini CLI. The host checks every choice against the providers that are signed in, their models and effort levels, and the concurrency limits. It never replaces a model silently.

**Implementation is hub and spoke.** Agents never talk to each other, only through the host.
- The Lead divides the approved plan into tasks with an owner, paths and dependencies. The host checks the division: known criteria, no cycles, no path with two owners at a time.
- Each worker has its own session and its own worktree from the same snapshot of the ticket workspace. Independent tasks run in parallel. A dependent task starts from the combined work of the tasks it needs.
- A worker can ask at most two questions. The Lead answers, and the answer becomes a shared decision (D40).
- The host brings the work into the ticket workspace. Conflicts go to the Lead, which also finishes the step in its own conversation.
- A failed worker gets one more try in a clean worktree. The results of the others stay. Its worktree is removed after the work is integrated.
- Rework goes to the Lead alone. Testing runs only on the integrated code.
- The team holds the workspace lease (D17) for the whole run. The commits that carry the work between worktrees are internal and never reach the ticket branch.

**Code Review is independent.** The Lead reviewer divides the scope. Reviewers run in parallel, read-only, in the ticket workspace on one fingerprint, each in a fresh session. They do not see the conversation of the author, the shared facts of the implementation or the conclusions of each other. After the parts, a pass over the whole change looks at contracts and dependencies between files. The Lead reviewer combines the findings and keeps their sources and contradictions.

**The host decides.** A blocking finding stays even when the Lead reviewer rejects it; the user then gets a yes or no question. A reviewer that fails twice blocks the step. Retry runs only the missing reviews. A failure, a timeout or an invalid answer is never an approval.
