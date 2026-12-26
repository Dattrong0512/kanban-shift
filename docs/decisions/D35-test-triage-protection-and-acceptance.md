# D35. Test triage, test protection and acceptance checks

[Back to the decision index](../decisions.md)

**Triage.** Every failed run gets a cause from a rule, then a read-only agent, or the user. The cause picks the next step and can never turn a failure into a pass.

| Cause | Next step |
|---|---|
| Code bug, regression | The agent fixes the code (uses the retry budget of 3) |
| Environment (missing browser, port in use, missing packages) | Blocked, with the way to repair it |
| Test outdated | The user approves the test update, or asks to fix the code |
| Unknown, no answer, invalid answer | The user decides |
| Flaky | Warning, the workflow goes on |

With several causes, environment comes first, then what the user must decide. An automatic fix starts only when every failure is caused by the code. Decisions of the user cost no retry. Failure text is untrusted data.

**Test protection.** A built-in `BeforeTesting` check, on by default per project. Existing tests and test runner settings that were changed, renamed or deleted since the ticket started need the user's approval before the tests run. New tests do not. An approval is bound to the exact set of changes and is checked again in the transaction that moves the ticket to Done, and before a reverted result is restored. A sync from the base branch does not raise it. An unknown start is never shown as safe. A permission to update an outdated test covers plain edits of the named files in one Implement run.

**Limits.** Tests inside production files (for example Rust) are not recognised. Protection compares with the base branch, so it ends when the ticket branch is merged there.

**Acceptance checks.** The Verification tab shows each criterion with its plan, tests, review result and the user's own check. A check counts only for this ticket version and this exact code. It informs and never blocks Done.
