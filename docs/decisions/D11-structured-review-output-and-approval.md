# D11. Structured review output and approval gates

[Back to the decision index](../decisions.md)

**Structured answers.** Every step returns JSON that the host validates: `--json-schema` for Claude Code, `outputSchema` for Codex, and strict raw or fenced JSON for Gemini CLI. An invalid answer gets one more try with the exact error, then the step is blocked. A verdict is never inferred from free text.

**The plan has no reviewer.** The agent that writes the code also explains and plans the ticket (D39). The host checks the plan: every confirmed acceptance criterion is covered, and earlier findings are answered. Open questions of the agent wait for the user. The result is stored as a **plan check**. The former Plan Review step is gone. A ticket that was in it is now in Plan, keeps its data and still waits for the approval or answer it needed. Older results and saved settings that name `planReview` count as Plan.

**The user approves the plan.** The project setting **Require plan approval** is on by default. A plan that the user edited always needs an approval. A plain **Answer** goes back to the agent. **Answer & implement** also allows one implementation of the next complete plan, without a second approval. This permission belongs to one ticket version, revision, plan version and set of questions. An edit, a new scope, a new question, a stop or an interruption ends it, and sending the same answer twice cannot start a second implementation. An automatic plan for a Jira update needs approval unless **Auto change code** is on (D23).

**Code Review.** Reviewers are read-only, in a fresh session, with a fingerprint before and after. The review passes only with an approving verdict, no blocker or major finding, every criterion judged, and passing tests for the same fingerprint, ticket version, revision and test commands. After it, Done needs the formal verification (D37). A review with a team follows D38.

**Findings.** The host gives each finding an ID (`F-n`) that is never used again. The author answers with `findingResponses`, the next review reports on them in `previousFindings`. A `question` waits for the user and costs no retry. Questions can be free text, yes or no, one choice, several choices or a list. The host checks option IDs and limits.

**Retry limits per revision:** 3 for Testing, 3 for Code Review and 5 for all returns to Implement. After that the ticket is blocked until the user changes the code or the scope.
