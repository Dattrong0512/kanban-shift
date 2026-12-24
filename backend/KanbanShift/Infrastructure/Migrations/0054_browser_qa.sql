-- 0054: Browser QA (D36). The BrowserQa module owns these tables. Files live below the shared evidence folder; deleting a file keeps its row.

CREATE TABLE qa_settings (
    project_id         TEXT    PRIMARY KEY REFERENCES projects(id) ON DELETE CASCADE,
    start_command      TEXT    NOT NULL,
    url                TEXT    NOT NULL,
    time_limit_minutes INTEGER NOT NULL,
    approved_at        INTEGER NOT NULL
) STRICT;

CREATE TABLE qa_runs (
    id                TEXT    PRIMARY KEY,
    ticket_id         TEXT    NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    project_id        TEXT    NOT NULL,
    session_id        TEXT,
    status            TEXT    NOT NULL CHECK (status IN ('running', 'completed', 'failed', 'cancelled', 'interrupted')),
    phase             TEXT    NOT NULL,
    code              TEXT,
    detail            TEXT,
    summary           TEXT,
    criteria_json     TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(criteria_json)),
    revision          INTEGER NOT NULL,
    url               TEXT    NOT NULL,
    actions           INTEGER NOT NULL DEFAULT 0,
    workspace_changed INTEGER NOT NULL DEFAULT 0 CHECK (workspace_changed IN (0, 1)),
    started_at        INTEGER NOT NULL,
    ended_at          INTEGER
) STRICT;

CREATE INDEX ix_qa_runs_ticket ON qa_runs(ticket_id, started_at);
CREATE UNIQUE INDEX ux_qa_runs_running ON qa_runs(ticket_id) WHERE status = 'running';

CREATE TABLE qa_evidence (
    id            TEXT    PRIMARY KEY,
    run_id        TEXT    NOT NULL REFERENCES qa_runs(id) ON DELETE CASCADE,
    kind          TEXT    NOT NULL CHECK (kind IN ('screenshot', 'log')),
    name          TEXT    NOT NULL,
    label         TEXT    NOT NULL,
    relative_path TEXT    NOT NULL,
    size_bytes    INTEGER NOT NULL,
    created_at    INTEGER NOT NULL,
    deleted_at    INTEGER,
    UNIQUE (run_id, name)
) STRICT;

CREATE TABLE qa_bugs (
    id          TEXT    PRIMARY KEY,
    run_id      TEXT    NOT NULL REFERENCES qa_runs(id) ON DELETE CASCADE,
    number      INTEGER NOT NULL,
    title       TEXT    NOT NULL,
    severity    TEXT    NOT NULL CHECK (severity IN ('critical', 'high', 'medium', 'low')),
    criterion   TEXT,
    steps_json  TEXT    NOT NULL CHECK (json_valid(steps_json)),
    expected    TEXT    NOT NULL,
    actual      TEXT    NOT NULL,
    evidence_id TEXT    REFERENCES qa_evidence(id) ON DELETE SET NULL,
    created_at  INTEGER NOT NULL,
    UNIQUE (run_id, number)
) STRICT;
