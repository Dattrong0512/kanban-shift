-- 0026: Agent approval modes (D15): per-project default approval level per provider
-- (with first-time Full access confirmation tracking) and per-session approval level.

CREATE TABLE project_provider_approvals (
    project_id               TEXT    NOT NULL,
    provider_kind            TEXT    NOT NULL CHECK (provider_kind IN ('claudeCode', 'codex', 'geminiCli')),
    approval_mode            TEXT    NOT NULL DEFAULT 'ask' CHECK (approval_mode IN ('ask', 'autoEdits', 'fullAccess', 'readOnly')),
    full_access_confirmed_at INTEGER,
    updated_at               INTEGER NOT NULL,
    PRIMARY KEY (project_id, provider_kind)
) STRICT;

ALTER TABLE agent_sessions ADD COLUMN approval_mode TEXT NOT NULL DEFAULT 'ask'
    CHECK (approval_mode IN ('ask', 'autoEdits', 'fullAccess', 'readOnly'));

UPDATE agent_sessions SET approval_mode = 'readOnly' WHERE mode IN ('ask', 'review');
