# D20. Testing strategy

[Back to the decision index](../decisions.md)

Automated tests cover unit state-machine/policy/slug logic, SQLite and real-Git integration tests, end-to-end workflows using in-repo fake CLIs (`FakeClaude`, `FakeCodex`, `FakeGemini`) and `FakeAtlassianMcp`, redacted CLI stream/schema contract replay tests, local security and crash-recovery tests, Vitest component/contrast tests, and Playwright Chromium E2E tests against the real Kestrel host. Real-CLI and real-Jira smoke tests are opt-in via environment variables (`KANBANSHIFT_LIVE`, `KANBANSHIFT_LIVE_JIRA`, `KANBANSHIFT_CLI_PROBE`) and never run in public CI.
