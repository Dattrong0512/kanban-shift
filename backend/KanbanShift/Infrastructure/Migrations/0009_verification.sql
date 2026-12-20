-- 0009: Verification (D10). Commands belong to the project and run only after the user approved them; only KanbanShift's
-- runs count as test results (tests an agent runs while implementing never do).

CREATE TABLE verification_commands (
    id          TEXT    PRIMARY KEY,
    project_id  TEXT    NOT NULL,
    name        TEXT    NOT NULL,
    command     TEXT    NOT NULL,
    cwd         TEXT    NOT NULL DEFAULT '',
    timeout_s   INTEGER NOT NULL DEFAULT 600 CHECK (timeout_s BETWEEN 5 AND 7200),
    required    INTEGER NOT NULL DEFAULT 1 CHECK (required IN (0, 1)),
    sort        INTEGER NOT NULL DEFAULT 0,
    source      TEXT    NOT NULL CHECK (source IN ('detected', 'user', 'agent')),
    status      TEXT    NOT NULL CHECK (status IN ('proposed', 'approved')),
    created_at  INTEGER NOT NULL,
    approved_at INTEGER
) STRICT;

CREATE INDEX ix_verification_commands_project ON verification_commands(project_id, sort);
CREATE UNIQUE INDEX ux_verification_commands_project_command ON verification_commands(project_id, command, cwd);

CREATE TABLE test_results (
    id                TEXT    PRIMARY KEY,
    ticket_id         TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    step_run_id       TEXT    NOT NULL REFERENCES step_runs(id) ON DELETE CASCADE,
    revision          INTEGER NOT NULL,
    ticket_version    INTEGER NOT NULL,
    config_hash       TEXT    NOT NULL,
    fingerprint_start TEXT,
    fingerprint_end   TEXT,
    status            TEXT    NOT NULL CHECK (status IN ('running', 'passed', 'failed', 'blocked', 'aborted', 'stale')),
    detail            TEXT,
    started_at        INTEGER NOT NULL,
    ended_at          INTEGER
) STRICT;

CREATE INDEX ix_test_results_ticket ON test_results(ticket_id, started_at DESC);

CREATE TABLE test_command_results (
    id             TEXT    PRIMARY KEY,
    test_result_id TEXT    NOT NULL REFERENCES test_results(id) ON DELETE CASCADE,
    command_id     TEXT    NOT NULL,
    name           TEXT    NOT NULL,
    command        TEXT    NOT NULL,
    required       INTEGER NOT NULL,
    exit_code      INTEGER,
    timed_out      INTEGER NOT NULL DEFAULT 0,
    duration_ms    INTEGER NOT NULL,
    output         TEXT    NOT NULL,
    sort           INTEGER NOT NULL
) STRICT;
