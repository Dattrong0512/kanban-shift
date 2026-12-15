-- 0008: Workflow engine (plan §7, D8, D11, D16, D17, D27, D30). The workflow module owns these tables; the board column of a
-- ticket is mirrored into `tickets` by the Tickets module from the WorkflowChanged event.

CREATE TABLE ticket_workflow (
    ticket_id             TEXT    PRIMARY KEY,
    project_id            TEXT    NOT NULL,
    col                   TEXT    NOT NULL CHECK (col IN ('backlog', 'explain', 'plan', 'planReview', 'implement', 'testing', 'codeReview', 'done')),
    substate              TEXT    NOT NULL CHECK (substate IN ('idle', 'running', 'awaitingUser', 'blocked', 'interrupted')),
    reason                TEXT,
    detail                TEXT,
    revision              INTEGER NOT NULL DEFAULT 1,
    used_plan_review      INTEGER NOT NULL DEFAULT 0,
    used_testing          INTEGER NOT NULL DEFAULT 0,
    used_code_review      INTEGER NOT NULL DEFAULT 0,
    used_implementation   INTEGER NOT NULL DEFAULT 0,
    invalid_retries       INTEGER NOT NULL DEFAULT 0,
    workspace_path        TEXT,
    workspace_mode        TEXT    CHECK (workspace_mode IS NULL OR workspace_mode IN ('worktree', 'localBranch')),
    branch                TEXT,
    code_provider         TEXT    CHECK (code_provider IS NULL OR code_provider IN ('claudeCode', 'codex')),
    code_profile_id       TEXT,
    review_provider       TEXT    CHECK (review_provider IS NULL OR review_provider IN ('claudeCode', 'codex')),
    review_profile_id     TEXT,
    started_at            INTEGER,
    updated_at            INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_ticket_workflow_project ON ticket_workflow(project_id);

-- One row per attempt of a step. Completion with another revision marks the run superseded (D27).
CREATE TABLE step_runs (
    id              TEXT    PRIMARY KEY,
    ticket_id       TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    step            TEXT    NOT NULL CHECK (step IN ('explain', 'plan', 'planReview', 'implement', 'testing', 'codeReview')),
    attempt         INTEGER NOT NULL,
    revision        INTEGER NOT NULL,
    ticket_version  INTEGER NOT NULL,
    plan_version    INTEGER,
    status          TEXT    NOT NULL CHECK (status IN ('running', 'succeeded', 'rejected', 'failed', 'blocked', 'interrupted', 'cancelled',
                                                       'superseded')),
    session_id      TEXT,
    brief           TEXT,
    note            TEXT,
    outcome_code    TEXT,
    outcome_detail  TEXT,
    fingerprint_start TEXT,
    fingerprint_end   TEXT,
    started_at      INTEGER NOT NULL,
    ended_at        INTEGER
) STRICT;

CREATE INDEX ix_step_runs_ticket ON step_runs(ticket_id, started_at DESC);
CREATE UNIQUE INDEX ux_step_runs_session ON step_runs(session_id) WHERE session_id IS NOT NULL;
CREATE UNIQUE INDEX ux_step_runs_running ON step_runs(ticket_id) WHERE status = 'running';

CREATE TABLE workflow_transitions (
    id            TEXT    PRIMARY KEY,
    ticket_id     TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    from_col      TEXT    NOT NULL,
    from_substate TEXT    NOT NULL,
    to_col        TEXT    NOT NULL,
    to_substate   TEXT    NOT NULL,
    reason        TEXT,
    cause         TEXT    NOT NULL,
    actor         TEXT    NOT NULL CHECK (actor IN ('user', 'system')),
    revision      INTEGER NOT NULL,
    at            INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_workflow_transitions_ticket ON workflow_transitions(ticket_id, at);

-- D30: the AC the workflow works against, per ticket version. Jira AC are confirmed implicitly at Start; AC proposed by
-- Explain are 'proposed' until the user confirms them ('kanbanshift' source).
CREATE TABLE workflow_ac (
    ticket_id      TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    ticket_version INTEGER NOT NULL,
    source         TEXT    NOT NULL CHECK (source IN ('jira', 'kanbanshift')),
    status         TEXT    NOT NULL CHECK (status IN ('proposed', 'confirmed')),
    items_json     TEXT    NOT NULL CHECK (json_valid(items_json)),
    created_at     INTEGER NOT NULL,
    confirmed_at   INTEGER,
    PRIMARY KEY (ticket_id, ticket_version)
) STRICT;

-- D16: plans are KanbanShift artifacts (never written to the workspace). Approved plans are immutable.
CREATE TABLE plans (
    id              TEXT    PRIMARY KEY,
    ticket_id       TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    ticket_version  INTEGER NOT NULL,
    version         INTEGER NOT NULL,
    markdown        TEXT    NOT NULL,
    ac_mapping_json TEXT    NOT NULL CHECK (json_valid(ac_mapping_json)),
    hash            TEXT    NOT NULL,
    status          TEXT    NOT NULL CHECK (status IN ('draft', 'approved', 'superseded')),
    created_by      TEXT    NOT NULL CHECK (created_by IN ('agent', 'user')),
    step_run_id     TEXT,
    created_at      INTEGER NOT NULL,
    approved_at     INTEGER,
    UNIQUE (ticket_id, version)
) STRICT;

CREATE TRIGGER trg_plans_approved_immutable
BEFORE UPDATE OF markdown, ac_mapping_json, hash, version, ticket_version ON plans
WHEN OLD.status = 'approved'
BEGIN
    SELECT RAISE(ABORT, 'approved plans are immutable');
END;

-- D11: structured review results (plan and final code review).
CREATE TABLE review_results (
    id                TEXT    PRIMARY KEY,
    step_run_id       TEXT    NOT NULL REFERENCES step_runs(id) ON DELETE CASCADE,
    ticket_id         TEXT    NOT NULL,
    kind              TEXT    NOT NULL CHECK (kind IN ('plan', 'code')),
    revision          INTEGER NOT NULL,
    ticket_version    INTEGER NOT NULL,
    plan_version      INTEGER,
    fingerprint_start TEXT,
    fingerprint_end   TEXT,
    ai_verdict        TEXT    CHECK (ai_verdict IS NULL OR ai_verdict IN ('approved', 'changes_requested')),
    effective         TEXT    NOT NULL CHECK (effective IN ('passed', 'rejected', 'invalid', 'stale')),
    summary           TEXT,
    findings_json     TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(findings_json)),
    ac_json           TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(ac_json)),
    gate_problems_json TEXT   NOT NULL DEFAULT '[]' CHECK (json_valid(gate_problems_json)),
    raw_json          TEXT,
    created_at        INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_review_results_ticket ON review_results(ticket_id, created_at DESC);
