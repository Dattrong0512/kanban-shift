# Test tab, evidence, automatic fixes, browser QA and usage

Goal: "verified" must be something the user can check. Flow: Implement → Test → Review → Done.

The shared foundation is in place: migration 0050 (`test_cases`, `test_evidence`), `Workflow/TestRuns/*`, `TestRunModels.cs`, the **Test** tab (`features/testing/`) and **Settings → Storage**. Three workers fill it in parallel, each in its own worktree and branch.

## Rules for every worker
- Follow `AGENTS.md`, the folder `AGENTS.md` files, `docs/decisions.md` and `docs/ui-guidelines.md`. English only. Clean-room (D19).
- A failed run can never become a pass. Evidence, QA and AC checks never change the Done gate.
- Nothing is written into a ticket worktree by KanbanShift (D24): fingerprints and diffs must stay clean.
- Redact text with `SecretRedactor` before storing it. Migrations are append-only; use only your own numbers.
- Stay inside your own files. Shared files (`WorkflowVerification.cs`, `WorkflowModels.cs`, `WorkflowModule.cs`, `workflowApi.ts`, `CHANGELOG.md`, `FEATURES.md`, `docs/decisions.md`): small additive edits only. Do not edit `CHANGELOG.md`, `FEATURES.md`, `README.md` or `docs/decisions.md`; report the lines you want there.

## Worker A — test report and evidence capture (migration 0051)
- `TestRunCollector`: recognise Playwright Test commands (direct `npx playwright test` and package scripts that call it). Add a JSON report, one retry (flaky), and screenshot, video and trace per `EvidenceMode`, without editing the user's config or repository; output goes to the evidence directory. If video or screenshot cannot be forced from outside, use a generated config outside the repository that extends the user's one; verify with a real Playwright run.
- Read JUnit XML and TRX through `ReportPath` (setting on a verification command: API, storage, form). `dotnet test` gets a TRX logger automatically only when that is safe for its runner. XML: DTDs off, size limits. No report: command result and log as today.
- Regression = the same test key passed in the previous run of the ticket and fails now. Criterion ids come from tags such as `@AC-03`.
- Evidence download endpoint: by id only, path containment check, safe content type, `nosniff`, never inline HTML/SVG. Works with the strict CSP; video supports ranges.
- `TestReport.tsx`: run number, totals, duration and browser; filters All / Failed / Passed / History; failed first and the first failure open; expected, actual, location, related AC, error, evidence, run history of that test; **Run again**, **View code**. "Before" screenshots only when a test attached one. Console and network errors: list them only when they can be read reliably, otherwise point to the trace.
- Report export (`verification-report?format=md|html`): tests, review, AC, diff summary, who coded and who reviewed ("Reviewed by the same agent" when true). No scripts, everything escaped, no video or trace, option to leave out Jira text.

## Worker B — triage, automatic fix, test protection, acceptance criteria (migrations 0052, 0053)
- `TestFailureTriage`. Rules first: missing browser, port in use, missing command, missing dependencies → environment error (blocked, with how to fix it). Build failures → code bug. Then a read-only agent compares failing tests with the criteria, plan and diff and picks codeBug, regression, testOutdated or unknown with a reason. Not sure, unavailable or invalid answer → unknown.
- Order for mixed causes: environment, then outdated or unknown (wait for the user), and automatic fix only when every remaining failure is codeBug or regression. Only automatic fixes spend the retry budget (3). Flaky: warn and go on to Review.
- `TestTriagePanel.tsx`: cause, reason, `Fixing with AI (1/3)`; environment: fix hint and **Run again**; outdated: **Approve** (the agent updates the test) and **Fix code instead**; unknown: **Fix with AI**, **Update test**, **Run again**. The user can change a cause.
- Test protection through the hook system: a built-in blocking `BeforeTesting` check, on by default, per project. Existing tests (and test runner config) that were changed, renamed or deleted since the base stop the ticket (`AwaitingUser`) before tests run; new tests pass. Card with the diff, **Approve** and **Let AI fix it**. An approval is bound to the exact set of changes. Re-check it in the Done transaction, so no path reaches Done without it. A fingerprint is a Git tree id, so `git diff-tree` between the base and the fingerprint gives the exact change set; syncing from the base branch must not raise it.
- Acceptance criteria: `AcceptancePanel.tsx` shows per criterion the plan's approach, related tests and results, the review result with evidence, and the user's confirmation bound to the fingerprint and ticket version. Criteria without a passing test are marked "Check by hand"; unconfirmed ones show a warning. It never blocks Done.

## Worker C — evidence manager, browser QA, usage (migrations 0054, 0055)
- **Settings → Storage → Evidence**: total size, runs and files; table by ticket and run with result, files, size; filter, sort, multi-select, delete. Deleting is permanent and always asks with the file count and size; it removes files only (`deleted_at`), never results. The run in progress cannot be deleted. Warning above a limit (default 2 GB, editable). Optional "keep the latest N runs per ticket", off by default; the latest run is always kept. Removing a ticket removes its evidence files. Path containment and no reparse points on every delete.
- **Browser QA**: the user presses **Run QA**; never blocks Done. The agent explores the app with Playwright CLI (`@playwright/cli`, Apache-2.0, not bundled: detect it and show how to install it). Two Markdown skills, embedded in KanbanShift and given to the agent through the brief or `kanbanshift_get_skill`: the Playwright skill and the KanbanShift QA skill (test by acceptance criterion, collect evidence, report bugs). No file goes into the repository. Per project: approved start command and a loopback URL. The agent may run only `playwright-cli` commands, may not edit files, and stays on the loopback origin. Bugs appear in `BrowserQaPanel.tsx` with steps and screenshots and **Send to agent** (changeCode).
- **Usage**: cost, tokens and time by workflow step; per ticket the steps and the share spent on rework; turns that match no run are "Unattributed"; CSV export with formula escaping. Keep the label "Estimated API cost".

## Done when
Each worker: unit and integration tests for its part, `dotnet format whitespace`, build, own test classes, frontend lint, typecheck and tests all pass. The orchestrator merges, runs the full `verify.ps1 -E2E`, updates decisions, README and changelog, and deletes this file.
