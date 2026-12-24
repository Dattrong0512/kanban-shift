-- 0052: Test protection and the source of a run's cause (D35). The Workflow module owns this table.
-- changes: the user approved exactly the set of test changes with this hash. files: the user allowed the next Implement run to change
-- these test files; used_at is set when the resulting change was accepted, so one approval covers one update.

CREATE TABLE test_change_approvals (
    id         TEXT    PRIMARY KEY,
    ticket_id  TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    kind       TEXT    NOT NULL CHECK (kind IN ('changes', 'files')),
    source     TEXT    NOT NULL CHECK (source IN ('user', 'testUpdate')),
    hash       TEXT,
    files_json TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(files_json)),
    revision   INTEGER NOT NULL,
    created_at INTEGER NOT NULL,
    used_at    INTEGER,
    CHECK ((kind = 'changes') = (hash IS NOT NULL))
) STRICT;

CREATE INDEX ix_test_change_approvals_ticket ON test_change_approvals(ticket_id, kind, created_at);

ALTER TABLE test_results ADD COLUMN cause_source TEXT CHECK (cause_source IS NULL OR cause_source IN ('rule', 'agent', 'user'));

-- A failed command without a report has its own cause, so a changed cause can be weighed against the other failures again.
ALTER TABLE test_command_results ADD COLUMN cause TEXT;
ALTER TABLE test_command_results ADD COLUMN cause_detail TEXT;
ALTER TABLE test_command_results ADD COLUMN cause_source TEXT CHECK (cause_source IS NULL OR cause_source IN ('rule', 'agent', 'user'));
