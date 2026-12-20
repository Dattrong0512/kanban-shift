-- 0037: Durable interactive terminal session metadata (D33: metadata only; never store PTY output or keystrokes).

CREATE TABLE terminal_sessions (
    id                      TEXT    PRIMARY KEY,
    project_id              TEXT    NOT NULL,
    ticket_id               TEXT    NOT NULL,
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
    hidden_at               INTEGER
) STRICT;

CREATE INDEX ix_terminal_sessions_project ON terminal_sessions(project_id, created_at);
CREATE INDEX ix_terminal_sessions_ticket ON terminal_sessions(ticket_id, created_at);
CREATE INDEX ix_terminal_sessions_cli_session ON terminal_sessions(cli_session_id) WHERE cli_session_id IS NOT NULL;
