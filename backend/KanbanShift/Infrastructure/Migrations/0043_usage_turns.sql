-- 0043: Per-turn usage telemetry and JSONL log indexing checkpoints owned by the Usage module (D5, D21).

CREATE TABLE IF NOT EXISTS usage_turns (
    id                    TEXT    PRIMARY KEY,
    source_key            TEXT    NOT NULL UNIQUE,
    source_kind           TEXT    NOT NULL CHECK (source_kind IN ('structured', 'terminal')),
    session_id            TEXT,
    terminal_id           TEXT,
    project_id            TEXT,
    ticket_id             TEXT,
    ticket_key            TEXT,
    cli_session_id        TEXT,
    workflow_step         TEXT,
    is_subagent           INTEGER NOT NULL DEFAULT 0 CHECK (is_subagent IN (0, 1)),
    subagent_id           TEXT,
    is_active             INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    provider              TEXT    NOT NULL,
    model                 TEXT    NOT NULL DEFAULT '',
    started_at            INTEGER NOT NULL,
    first_token_at        INTEGER,
    ended_at              INTEGER,
    model_ms              INTEGER,
    tool_ms               INTEGER,
    status                TEXT    NOT NULL DEFAULT 'ok' CHECK (status IN ('ok', 'error', 'rate_limited', 'interrupted')),
    error_code            TEXT,
    input_tokens          INTEGER NOT NULL DEFAULT 0,
    output_tokens         INTEGER NOT NULL DEFAULT 0,
    cache_read_tokens     INTEGER NOT NULL DEFAULT 0,
    cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
    context_used_tokens   INTEGER,
    context_window        INTEGER,
    reported_cost_usd     REAL,
    estimated_cost_usd    REAL,
    tool_calls            INTEGER NOT NULL DEFAULT 0
) STRICT;

CREATE INDEX IF NOT EXISTS ix_usage_turns_started_at ON usage_turns(started_at DESC);
CREATE INDEX IF NOT EXISTS ix_usage_turns_project_started ON usage_turns(project_id, started_at DESC);
CREATE INDEX IF NOT EXISTS ix_usage_turns_ticket_started ON usage_turns(ticket_id, started_at DESC);
CREATE INDEX IF NOT EXISTS ix_usage_turns_session_started ON usage_turns(session_id, started_at DESC);
CREATE INDEX IF NOT EXISTS ix_usage_turns_terminal_started ON usage_turns(terminal_id, started_at DESC);
CREATE INDEX IF NOT EXISTS ix_usage_turns_provider_model ON usage_turns(provider, model, started_at DESC);
CREATE INDEX IF NOT EXISTS ix_usage_turns_cli_session ON usage_turns(provider, cli_session_id);

CREATE TABLE IF NOT EXISTS usage_log_checkpoints (
    file_path       TEXT    PRIMARY KEY,
    provider        TEXT    NOT NULL,
    file_size       INTEGER NOT NULL,
    mtime_ms        INTEGER NOT NULL,
    cli_session_id  TEXT,
    workspace_path  TEXT,
    last_indexed_at INTEGER NOT NULL
) STRICT;
