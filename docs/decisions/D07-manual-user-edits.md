# D7. Manual user edits

[Back to the decision index](../decisions.md)

When a ticket is in Testing, Code Review, or Done with no writing agent active and its workspace fingerprint changes, KanbanShift invalidates test and review evidence, emits `VerificationInvalidated`, and moves the ticket to `Testing / AwaitingUser`. The user chooses whether to run tests, ask the agent to adjust code, or revert the workspace (reverting restores the prior fingerprint and revalidates prior evidence). KanbanShift never auto-runs tests on file edits. A file that the user edits in the diff (D26) is such an edit.
