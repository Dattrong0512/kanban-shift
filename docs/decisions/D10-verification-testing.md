# D10. Verification (Testing)

[Back to the decision index](../decisions.md)

Verification commands belong to project configuration; KanbanShift suggests commands deterministically from repository build files, and the user must approve every command before it runs. Only KanbanShift's Verification module executes Testing in the ticket workspace (capturing start/end fingerprints, exit codes, and redacted output); tests run ad hoc by an agent during Implement never count as verification. Passing all required checks with an unchanged fingerprint advances to Code Review, failure returns to Implement with truncated output, and missing commands or timeouts move to Blocked. [D34](D34-test-reports-and-evidence.md) covers the options added for reports, and [D35](D35-test-triage-protection-and-acceptance.md) what happens after a failure.
