# D16. Explain and Plan as SQLite artifacts

[Back to the decision index](../decisions.md)

Explain stays on its column when the summary is ready. Moving the ticket to Plan confirms that the user is ready to continue, and carries the user's answers to Explain's questions into the plan (also when the step is retried). The latest successful Explain must match the ticket version and workflow revision: `POST /workflow/start` (even with `OpenTerminal=true` and a later `TargetColumn`), Jira requirement updates (`TicketChanged` while in Explain), and `Rework(changeCode)` from Explain all enforce the Explain-first gate (`explain_required`) before entering Plan or Implement, and handing back an editing terminal while in `(Explain, Idle)` with a passed Explain releases the lease without re-running Explain. Subsequent steps use the existing review and verification gates.

Explain summaries and implementation plans are stored in SQLite with version numbers and content hashes rather than written into the Git workspace, so they never pollute diffs or invalidate fingerprints. Approved plans are immutable (enforced by a SQLite trigger); editing a plan in the UI creates a new draft version and re-enters Plan Review. Agents read plans via step briefs and `kanbanshift_get_plan`, while exporting a plan file to the repository is an explicit manual action counted like any workspace change.
