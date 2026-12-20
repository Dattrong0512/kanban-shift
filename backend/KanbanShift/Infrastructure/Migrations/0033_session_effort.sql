-- 0033: Reasoning effort chosen for an agent session (Claude Code --effort, Codex turn effort); NULL = the CLI's default.
ALTER TABLE agent_sessions ADD COLUMN effort TEXT;
