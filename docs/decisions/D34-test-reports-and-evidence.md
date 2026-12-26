# D34. Test reports and evidence

[Back to the decision index](../decisions.md)

**What runs.** The approved command text always stays (D10). KanbanShift only appends options that the runner supports: a generated Playwright config that extends the project's own one and adds a JSON report, one retry, screenshot, video and trace; or a TRX logger for `dotnet test` on VSTest. Other runners name a JUnit XML or TRX file as **Report file**. Commands in a form KanbanShift cannot read for sure run exactly as approved, and the report says why there is no evidence.

**What decides.** Only the exit code of a command decides, never the report. If the added options may have caused a failure (no test ran, or a test records its own trace), the approved command runs again unchanged and only that result counts. A test that passes after a retry is **flaky**: a warning, not a clean pass. A **regression** is a test whose latest earlier result on the same ticket was a clean pass.

**Missing browsers.** The browsers of a project's own Playwright belong to the Playwright version of that project, so the installer cannot bring them. When an approved command fails because they are missing, KanbanShift downloads them once with that same Playwright (Node or .NET), and runs the command again. Only the second run counts. The denied commands of D15 still apply. When the download fails, the run is an environment error that says what to do.

**Where evidence lives.** `artifacts\evidence\<ticket>\<run>\` in the app data folder, never in a workspace, so fingerprints stay clean (D6, D24). Per project: every test (default) or failed tests only. Evidence is served by id with a containment check, a type from the file extension, `nosniff` and a sandbox policy. Text from reports is redacted before it is stored. At most 5,000 tests are stored per command, failed ones first. Screenshots, videos and traces are not redacted: they show what the test showed.

**Deleting.** Files are deleted only when the user confirms the exact count and size, when the optional "keep the latest N runs" rule applies (off by default, always keeps the latest run), or when the ticket is removed. Results, history and gates never change. Links are never followed.

**Export.** The Markdown and HTML reports hold no script, screenshot, video or trace. Jira text can be left out. The report says when the same agent wrote and reviewed the code.
