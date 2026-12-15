-- 0001: infrastructure tables (plan §6.1 "Infrastructure"). Module tables arrive with their milestones.
-- Conventions (P-2, P-3): STRICT tables, ULID TEXT ids, Unix-ms INTEGER timestamps, JSON as TEXT with json_valid.

CREATE TABLE events (
    id              TEXT    PRIMARY KEY,
    type            TEXT    NOT NULL,
    project_id      TEXT,
    ticket_id       TEXT,
    session_id      TEXT,
    workflow_run_id TEXT,
    payload_json    TEXT    NOT NULL CHECK (json_valid(payload_json)),
    at              INTEGER NOT NULL
) STRICT;
CREATE INDEX ix_events_ticket ON events(ticket_id, at) WHERE ticket_id IS NOT NULL;
CREATE INDEX ix_events_type_at ON events(type, at);

CREATE TABLE outbox (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    event_id      TEXT    NOT NULL UNIQUE REFERENCES events(id),
    dispatched_at INTEGER,
    attempts      INTEGER NOT NULL DEFAULT 0,
    last_error    TEXT
) STRICT;
CREATE INDEX ix_outbox_pending ON outbox(id) WHERE dispatched_at IS NULL;

CREATE TABLE jobs (
    id           TEXT    PRIMARY KEY,
    kind         TEXT    NOT NULL,
    payload_json TEXT    NOT NULL CHECK (json_valid(payload_json)),
    dedupe_key   TEXT,
    status       TEXT    NOT NULL CHECK (status IN ('pending', 'running', 'succeeded', 'failed', 'cancelled')),
    run_after    INTEGER NOT NULL,
    attempts     INTEGER NOT NULL DEFAULT 0,
    max_attempts INTEGER NOT NULL DEFAULT 5,
    locked_until INTEGER,
    last_error   TEXT,
    created_at   INTEGER NOT NULL,
    finished_at  INTEGER
) STRICT;
CREATE UNIQUE INDEX ux_jobs_dedupe_active ON jobs(dedupe_key) WHERE dedupe_key IS NOT NULL AND status IN ('pending', 'running');
CREATE INDEX ix_jobs_due ON jobs(status, run_after);

-- D9 Process Registry: (pid, process_start_time FILETIME ticks) identifies a process; mismatch = PID reused.
CREATE TABLE processes (
    id                    TEXT    PRIMARY KEY,
    kind                  TEXT    NOT NULL,
    pid                   INTEGER NOT NULL,
    process_start_time    INTEGER NOT NULL,
    session_id            TEXT,
    workspace_id          TEXT,
    command_line_redacted TEXT    NOT NULL,
    status                TEXT    NOT NULL CHECK (status IN ('running', 'exited', 'killed', 'orphan_killed', 'gone')),
    exit_code             INTEGER,
    started_at            INTEGER NOT NULL,
    ended_at              INTEGER
) STRICT;
CREATE INDEX ix_processes_running ON processes(status) WHERE status = 'running';

CREATE TABLE execution_logs (
    id      INTEGER PRIMARY KEY AUTOINCREMENT,
    scope   TEXT    NOT NULL,
    ref_id  TEXT,
    level   TEXT    NOT NULL CHECK (level IN ('trace', 'debug', 'info', 'warn', 'error')),
    message TEXT    NOT NULL,
    at      INTEGER NOT NULL
) STRICT;
CREATE INDEX ix_execution_logs_ref ON execution_logs(scope, ref_id, at);
