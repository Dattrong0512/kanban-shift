# D27. Four independent version counters

[Back to the decision index](../decisions.md)

KanbanShift separates four counters so retries and edits never conflate distinct changes: **Ticket version** (increments when imported requirement/AC hash changes), **Plan version** (increments on new or user-edited plans), **Workflow revision** (increments on human rework intent or applying a new ticket version, resetting retry budgets once per revision), and **Workspace fingerprint** (changes whenever non-ignored workspace content changes). Automatic Testing/Review retries and manual edits do not increment workflow revision. Every step run records its `(ticketVersion, workflowRevision, planVersion)`; completions from older revisions become `Superseded`, and the Final Code Review gate verifies all four align before Done.

Multiple pending imports coalesce into one workflow revision on application. Ticket history compares requirements and criteria only, because older plans are not kept (D16). All step runs stay stored (retry counts, session resume, the review dialogue and evidence read them), but the ticket shows only the latest run of each step that still fits the current state. The Changes pane reads current Git state. Verification fingerprints stay with their original runs.
