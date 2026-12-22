# D4. Official agent CLI integration over structured stdio

[Back to the decision index](../decisions.md)

KanbanShift spawns locally installed official CLIs directly from C# over structured stdio protocols for workflow steps (`Explain`, `Plan`, `Plan Review`, `Implement`, `Testing`, `Code Review`) so JSON verdicts remain deterministic (D11): Claude Code (`stream-json` + control protocol), native `codex.exe app-server` (JSON-RPC NDJSON), and Gemini CLI (`--acp` JSON-RPC 2.0 NDJSON, with legacy headless fallback). Interactive ticket terminal sessions run the provider's official interactive CLI over Windows ConPTY (D33). Child processes receive a strict environment allowlist (never a blacklist) plus explicit injections, preventing ambient API keys or bearer tokens from overriding subscription auth. Capabilities and models are discovered from each CLI at runtime and guarded by redacted replay contract tests.
