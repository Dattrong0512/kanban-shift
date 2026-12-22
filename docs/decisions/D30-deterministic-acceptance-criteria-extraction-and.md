# D30. Deterministic Acceptance Criteria extraction and stable IDs

[Back to the decision index](../decisions.md)

Acceptance criteria are parsed from a configured Jira custom field or description heading. Explicit criteria keep stable IDs across ticket versions. When Jira has no criteria, Explain uses the description and linked context. The user moves the ticket to Plan after reading Explain. Legacy tickets awaiting AC confirmation can still confirm edited criteria or continue without explicit AC.
