# D36. Browser QA started by the user

[Back to the decision index](../decisions.md)

**What it is.** The user presses **Run QA**. An agent tests the ticket's app like a user, criterion by criterion, and reports bugs with steps and screenshots. A bug can be sent to the coding agent. QA never starts by itself and never changes the Done gate. Repeatable browser tests stay Playwright Test commands (D10).

**The host drives the browser.** The agent gets no shell and no edit tools. It calls `qa_*` tools of the `kanbanshift` MCP server (D14). Each tool runs one fixed command of the Playwright CLI, and the host checks every argument. Only sessions of a QA step see these tools. There is no tool for scripts, uploads, cookies or storage.

**Isolation.** Only the loopback address of the application can be opened. KanbanShift proves this on every run before it opens the app, and does not start when another port can be reached. A loopback address in a visible parameter, such as `API_URL`, is allowed too. The browser has an empty profile. The app and the browser run in Job Objects and end with the run (D9). The start command needs the user's approval and passes the built-in deny rules (D15). The run holds the workspace lease (D17).

**Applications and accounts.** A project has one or more applications, each with a start command, an address, test accounts and custom parameters (environment variables of the start command). For a run the user ticks applications and accounts, and can add instructions. Every combination gets its own browser window with an empty profile, at most 12.

**Secrets.** Passwords and secret parameters are kept in Windows Credential Manager. The agent never sees one: it asks the host to type the password into a field, and the CLI prints the name instead of the value. Outputs and logs are redacted.

**Setup.** The Playwright CLI and its Node.js come with the installer. It drives the installed Edge or Chrome, or a Chromium that KanbanShift downloads when there is neither (D31). An agent with read-only tools can find the applications of a repository. It only proposes them. The user reviews, approves and saves.

**Solver cases.** Counterexamples of formal verification (D37) are given to the agent as cases to try in the app.

**Provider.** Every agent. It uses the agent of the ticket's review, then the one that writes the code, unless the user picks one. All run read-only, and only the host's tools reach the browser.

**Result.** Without a final report from the agent the run is incomplete. It is never shown as "No bugs found".
