-- 0007: Agent sessions (plan §6.1, §9, §10, D9, D17, D18). Deltas are not stored as events: assistant text lives in
-- session_messages (flushed as `partial` every second, `complete` at the end); everything else is a session_event.

CREATE TABLE agent_sessions (
    id             TEXT    PRIMARY KEY,
    project_id     TEXT    NOT NULL,
    ticket_id      TEXT,
    provider_kind  TEXT    NOT NULL CHECK (provider_kind IN ('claudeCode', 'codex')),
    profile_id     TEXT,
    model          TEXT,
    mode           TEXT    NOT NULL CHECK (mode IN ('ask', 'write', 'review')),
    workspace_path TEXT    NOT NULL,
    system_prompt  TEXT,
    output_schema  TEXT,
    cli_session_id TEXT,
    status         TEXT    NOT NULL CHECK (status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle', 'completed', 'failed',
                                                      'cancelled', 'interrupted')),
    status_code    TEXT,
    status_detail  TEXT,
    last_seq       INTEGER NOT NULL DEFAULT 0,
    usage_json     TEXT    CHECK (usage_json IS NULL OR json_valid(usage_json)),
    created_at     INTEGER NOT NULL,
    queued_at      INTEGER NOT NULL,
    started_at     INTEGER,
    ended_at       INTEGER
) STRICT;

CREATE INDEX ix_agent_sessions_ticket ON agent_sessions(ticket_id, created_at);
CREATE INDEX ix_agent_sessions_status ON agent_sessions(status, queued_at);

CREATE TABLE session_events (
    session_id   TEXT    NOT NULL REFERENCES agent_sessions(id) ON DELETE CASCADE,
    seq          INTEGER NOT NULL,
    type         TEXT    NOT NULL,
    payload_json TEXT    NOT NULL CHECK (json_valid(payload_json)),
    at           INTEGER NOT NULL,
    PRIMARY KEY (session_id, seq)
) STRICT, WITHOUT ROWID;

CREATE TABLE session_messages (
    id           TEXT    PRIMARY KEY,
    session_id   TEXT    NOT NULL REFERENCES agent_sessions(id) ON DELETE CASCADE,
    seq_first    INTEGER NOT NULL,
    seq_last     INTEGER NOT NULL,
    role         TEXT    NOT NULL CHECK (role IN ('user', 'assistant')),
    content      TEXT    NOT NULL,
    status       TEXT    NOT NULL CHECK (status IN ('queued', 'partial', 'complete')),
    created_at   INTEGER NOT NULL,
    completed_at INTEGER
) STRICT;

CREATE INDEX ix_session_messages_session ON session_messages(session_id, status, created_at);

CREATE TABLE approval_requests (
    id           TEXT    PRIMARY KEY,
    session_id   TEXT    NOT NULL REFERENCES agent_sessions(id) ON DELETE CASCADE,
    ticket_id    TEXT,
    request_id   TEXT    NOT NULL,
    tool_name    TEXT,
    payload_json TEXT    NOT NULL CHECK (json_valid(payload_json)),
    status       TEXT    NOT NULL CHECK (status IN ('pending', 'allowed', 'denied', 'expired')),
    decided_by   TEXT,
    created_at   INTEGER NOT NULL,
    resolved_at  INTEGER,
    UNIQUE (session_id, request_id)
) STRICT;
