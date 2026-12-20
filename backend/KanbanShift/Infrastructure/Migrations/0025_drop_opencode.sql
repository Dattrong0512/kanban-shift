-- 0025: Remove OpenCode support — delete any historical OpenCode sessions and narrow provider_kind CHECK.
UPDATE step_runs
SET session_id = NULL
WHERE session_id IN (SELECT id FROM agent_sessions WHERE lower(provider_kind) = 'opencode');

DELETE FROM workspace_leases
WHERE holder_kind = 'session'
  AND holder_id IN (SELECT id FROM agent_sessions WHERE lower(provider_kind) = 'opencode');

DELETE FROM approval_requests
WHERE session_id IN (SELECT id FROM agent_sessions WHERE lower(provider_kind) = 'opencode');

DELETE FROM session_messages
WHERE session_id IN (SELECT id FROM agent_sessions WHERE lower(provider_kind) = 'opencode');

DELETE FROM session_events
WHERE session_id IN (SELECT id FROM agent_sessions WHERE lower(provider_kind) = 'opencode');

DELETE FROM agent_sessions
WHERE lower(provider_kind) = 'opencode';

ALTER TABLE agent_sessions ADD COLUMN session_provider TEXT NOT NULL DEFAULT 'claudeCode'
    CHECK (session_provider IN ('claudeCode', 'codex', 'geminiCli'));
UPDATE agent_sessions SET session_provider = provider_kind;
ALTER TABLE agent_sessions DROP COLUMN provider_kind;
ALTER TABLE agent_sessions RENAME COLUMN session_provider TO provider_kind;
