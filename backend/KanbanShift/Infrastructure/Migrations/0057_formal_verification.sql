-- 0057: Formal verification with Z3 (D37). The FormalVerification module owns these tables.

CREATE TABLE formal_settings (
    project_id TEXT    PRIMARY KEY REFERENCES projects(id) ON DELETE CASCADE,
    automatic  INTEGER NOT NULL CHECK (automatic IN (0, 1))
) STRICT;

CREATE TABLE formal_runs (
    id          TEXT    PRIMARY KEY,
    ticket_id   TEXT    NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    project_id  TEXT    NOT NULL,
    status      TEXT    NOT NULL CHECK (status IN ('running', 'completed', 'failed', 'cancelled', 'interrupted')),
    phase       TEXT    NOT NULL,
    detail      TEXT,
    summary     TEXT,
    revision    INTEGER NOT NULL,
    fingerprint TEXT,
    checks_json TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(checks_json)),
    started_at  INTEGER NOT NULL,
    ended_at    INTEGER
) STRICT;

CREATE INDEX ix_formal_runs_ticket ON formal_runs(ticket_id, started_at);
CREATE UNIQUE INDEX ux_formal_runs_running ON formal_runs(ticket_id) WHERE status = 'running';
