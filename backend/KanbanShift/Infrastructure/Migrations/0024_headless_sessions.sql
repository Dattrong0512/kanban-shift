-- 0024: Widen agent_sessions.provider_kind for verified headless read-only adapters (Gemini CLI, OpenCode).
-- Preserve all existing provider identities without rebuilding the parent table (ON DELETE CASCADE).
ALTER TABLE agent_sessions ADD COLUMN session_provider TEXT NOT NULL DEFAULT 'claudeCode'
    CHECK (session_provider IN ('claudeCode', 'codex', 'geminiCli', 'openCode'));
UPDATE agent_sessions SET session_provider = provider_kind;
ALTER TABLE agent_sessions DROP COLUMN provider_kind;
ALTER TABLE agent_sessions RENAME COLUMN session_provider TO provider_kind;
