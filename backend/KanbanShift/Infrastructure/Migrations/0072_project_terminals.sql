-- 0072: D42 + D44: allow project chat terminals without a ticket (nullable ticket_id).
-- Preserves all existing rows, columns, CHECK constraints, and indexes.
-- A ticketless terminal row must belong to a chat session (chat_session_id IS NOT NULL).

CREATE TABLE terminal_sessions_new (
    id                      TEXT    PRIMARY KEY,
    project_id              TEXT    NOT NULL,
    ticket_id               TEXT,
    provider_kind           TEXT    NOT NULL CHECK (provider_kind IN ('claudeCode', 'codex', 'geminiCli')),
    profile_id              TEXT,
    model                   TEXT,
    effort                  TEXT,
    role                    TEXT    NOT NULL CHECK (role IN ('code', 'review')),
    permission_mode         TEXT    NOT NULL CHECK (permission_mode IN ('default', 'acceptEdits', 'bypassPermissions', 'fullAccess', 'readOnly')),
    cli_session_id          TEXT,
    resumed_from_session_id TEXT,
    replaced_terminal_id    TEXT,
    workspace_path          TEXT    NOT NULL,
    codex_home_path         TEXT,
    status                  TEXT    NOT NULL CHECK (status IN ('queued', 'starting', 'running', 'exited', 'stopped', 'failed', 'interrupted')),
    exit_code               INTEGER,
    error_detail            TEXT,
    created_at              INTEGER NOT NULL,
    started_at              INTEGER,
    ended_at                INTEGER,
    hidden_at               INTEGER,
    chat_session_id         TEXT,
    CHECK (ticket_id IS NOT NULL OR chat_session_id IS NOT NULL)
) STRICT;

INSERT INTO terminal_sessions_new (
    id, project_id, ticket_id, provider_kind, profile_id, model, effort, role, permission_mode,
    cli_session_id, resumed_from_session_id, replaced_terminal_id, workspace_path, codex_home_path,
    status, exit_code, error_detail, created_at, started_at, ended_at, hidden_at, chat_session_id
)
SELECT
    id, project_id, ticket_id, provider_kind, profile_id, model, effort, role, permission_mode,
    cli_session_id, resumed_from_session_id, replaced_terminal_id, workspace_path, codex_home_path,
    status, exit_code, error_detail, created_at, started_at, ended_at, hidden_at, chat_session_id
FROM terminal_sessions;

DROP TABLE terminal_sessions;

ALTER TABLE terminal_sessions_new RENAME TO terminal_sessions;

CREATE INDEX ix_terminal_sessions_project ON terminal_sessions(project_id, created_at);
CREATE INDEX ix_terminal_sessions_ticket ON terminal_sessions(ticket_id, created_at) WHERE ticket_id IS NOT NULL;
CREATE INDEX ix_terminal_sessions_cli_session ON terminal_sessions(cli_session_id) WHERE cli_session_id IS NOT NULL;
CREATE INDEX ix_terminal_sessions_chat_session ON terminal_sessions(chat_session_id) WHERE chat_session_id IS NOT NULL;
