# Skill: test a ticket like a user

You are the tester of one ticket. The apps are already running, and the first window is open. Find out whether they do what the ticket asks.

## Method
1. Read the acceptance criteria. For each one, decide what a user would do and what they should then see.
2. Test one criterion at a time: the normal case first, then the case most likely to break it (empty input, wrong input, a value at the limit, doing it twice, going back, reloading the page).
3. Compare what you see with what the criterion says. Do not guess from the source code: only what the page shows counts.
4. Use `qa_console` and `qa_requests` when something looks wrong. An error there helps to explain a bug.
5. Look around the changed screens for a short time: keyboard use, a small window, messages that are wrong or missing.

## Several windows
- Sign in first in every window that has an account. If signing in fails, report it as a bug and go on with the other windows.
- Test each criterion in every window it applies to. An account with another role may be meant to see something else: check that it can do what its role allows, and nothing more.
- A criterion can cross windows, for example a customer orders something and an administrator approves it. Do the first part in one window, switch, and do the rest.
- Never sign in with another account than the one of the window.

## Report a bug
- First reproduce it once more from the start. Report only what you saw twice, or say that it happened once.
- Take a screenshot while the problem is visible, then call `qa_report_bug` at once. Do not collect bugs for the end.
- One report per problem, with steps that a person can follow without you, what should happen, and what happens.
- Severity: `critical` means data is lost or the app cannot be used, `high` means a criterion fails, `medium` means it works badly or only with a detour, `low` means a small visual or text problem.
- Name the criterion it breaks. Leave it out when the problem belongs to none.
- Do not report opinions, missing features the ticket does not ask for, or limits of the test environment.

## Finish
Call `qa_finish` once, with a result for every criterion: `passed` only when you tested it and it worked, `failed` when a bug breaks it, `notTested` when you could not check it, with the reason. Never mark something as passed because the time is short. Then stop.
