# Security Policy

KanbanShift is a local-first tool: it listens only on `127.0.0.1`, authenticates its window or browser with a single-use bootstrap token and an in-memory session cookie, and stores credentials in Windows Credential Manager or the macOS Keychain.

## Reporting a vulnerability
Please **do not open a public issue**. Use GitHub's *private vulnerability reporting* ("Report a vulnerability" on the Security tab). We aim to acknowledge within 7 days.

## Scope
In scope: the local HTTP/SignalR API, bootstrap/session handling, the Agent MCP proxy, credential handling, process isolation, secret redaction, rendering of untrusted content (Jira, AI output, tool output).

Out of scope (documented non-goals): malicious processes running as the same Windows user, a compromised OS, or administrators.
