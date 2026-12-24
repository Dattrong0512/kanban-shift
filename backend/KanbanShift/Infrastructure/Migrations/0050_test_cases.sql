-- 0050: Single test cases and their evidence files (D34). The Workflow module owns these tables.
-- Evidence files live under artifacts\evidence\<ticket>\<test result>\, never in a workspace. Deleting a file keeps its row
-- (deleted_at), so results, history and gates never depend on evidence.

ALTER TABLE verification_commands ADD COLUMN report_path TEXT;

ALTER TABLE test_results ADD COLUMN cause TEXT;
ALTER TABLE test_results ADD COLUMN cause_detail TEXT;

CREATE TABLE test_cases (
    id             TEXT    PRIMARY KEY,
    test_result_id TEXT    NOT NULL REFERENCES test_results(id) ON DELETE CASCADE,
    command_name   TEXT    NOT NULL,
    test_key       TEXT    NOT NULL,
    title          TEXT    NOT NULL,
    suite          TEXT,
    file           TEXT,
    line           INTEGER,
    browser        TEXT,
    status         TEXT    NOT NULL CHECK (status IN ('passed', 'failed', 'flaky', 'skipped')),
    regression     INTEGER NOT NULL DEFAULT 0 CHECK (regression IN (0, 1)),
    duration_ms    INTEGER NOT NULL DEFAULT 0,
    retries        INTEGER NOT NULL DEFAULT 0,
    expected       TEXT,
    actual         TEXT,
    error          TEXT,
    steps_json     TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(steps_json)),
    criteria_json  TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(criteria_json)),
    cause          TEXT,
    cause_detail   TEXT,
    cause_source   TEXT    CHECK (cause_source IS NULL OR cause_source IN ('rule', 'agent', 'user')),
    sort           INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_test_cases_result ON test_cases(test_result_id, sort);
CREATE INDEX ix_test_cases_key ON test_cases(test_key);

CREATE TABLE test_evidence (
    id             TEXT    PRIMARY KEY,
    test_result_id TEXT    NOT NULL REFERENCES test_results(id) ON DELETE CASCADE,
    test_case_id   TEXT    REFERENCES test_cases(id) ON DELETE CASCADE,
    kind           TEXT    NOT NULL CHECK (kind IN ('screenshot', 'video', 'trace', 'log', 'report', 'other')),
    label          TEXT    NOT NULL,
    relative_path  TEXT    NOT NULL,
    content_type   TEXT    NOT NULL,
    size_bytes     INTEGER NOT NULL,
    created_at     INTEGER NOT NULL,
    deleted_at     INTEGER
) STRICT;

CREATE INDEX ix_test_evidence_result ON test_evidence(test_result_id);
CREATE INDEX ix_test_evidence_case ON test_evidence(test_case_id);
