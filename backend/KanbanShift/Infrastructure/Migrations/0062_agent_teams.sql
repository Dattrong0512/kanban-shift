-- 0062: Agent teams (D38). A step can use several agents: a Lead that divides the work, and workers or reviewers that do the parts.

-- Workflow
ALTER TABLE ticket_workflow ADD COLUMN team_json TEXT CHECK (team_json IS NULL OR json_valid(team_json));
ALTER TABLE step_runs ADD COLUMN phase TEXT;
ALTER TABLE step_runs ADD COLUMN snapshot_commit TEXT;

-- What a team run must still know after a restart: conflicts, files outside a task, and the run that owns its Git refs.
ALTER TABLE step_runs ADD COLUMN team_state_json TEXT CHECK (team_state_json IS NULL OR json_valid(team_state_json));

CREATE TABLE step_agents (
    id            TEXT    PRIMARY KEY,
    step_run_id   TEXT    NOT NULL REFERENCES step_runs(id) ON DELETE CASCADE,
    ticket_id     TEXT    NOT NULL,
    role          TEXT    NOT NULL CHECK (role IN ('split', 'worker', 'reviewer', 'clarify')),
    position      INTEGER NOT NULL,
    attempt       INTEGER NOT NULL,
    label         TEXT    NOT NULL,
    agent_json    TEXT    NOT NULL CHECK (json_valid(agent_json)),
    task_json     TEXT    CHECK (task_json IS NULL OR json_valid(task_json)),
    status        TEXT    NOT NULL CHECK (status IN ('running', 'succeeded', 'failed', 'cancelled', 'interrupted')),
    session_id    TEXT,
    worktree_path TEXT,
    result_commit TEXT,
    output_json   TEXT    CHECK (output_json IS NULL OR json_valid(output_json)),
    detail        TEXT,
    started_at    INTEGER NOT NULL,
    ended_at      INTEGER,
    UNIQUE (step_run_id, role, position, attempt)
) STRICT;

CREATE UNIQUE INDEX ux_step_agents_session ON step_agents(session_id) WHERE session_id IS NOT NULL;
CREATE INDEX ix_step_agents_ticket ON step_agents(ticket_id, started_at DESC);

-- Sessions
ALTER TABLE agent_sessions ADD COLUMN step_group TEXT;
ALTER TABLE agent_sessions ADD COLUMN agent_label TEXT;
ALTER TABLE agent_sessions ADD COLUMN agent_role TEXT;

-- Usage. Empty for turns from before roles were recorded: nobody knows which agent they belong to.
ALTER TABLE usage_turns ADD COLUMN agent_role TEXT;

-- Formal verification: the agent that wrote the claims. Empty for older runs.
ALTER TABLE formal_runs ADD COLUMN provider TEXT;
ALTER TABLE formal_runs ADD COLUMN profile_id TEXT;
ALTER TABLE formal_runs ADD COLUMN model TEXT;
ALTER TABLE formal_runs ADD COLUMN effort TEXT;
ALTER TABLE formal_runs ADD COLUMN cli_session_id TEXT;

-- Browser QA: the provider is known since 0061.
ALTER TABLE qa_runs ADD COLUMN profile_id TEXT;
ALTER TABLE qa_runs ADD COLUMN model TEXT;
ALTER TABLE qa_runs ADD COLUMN effort TEXT;
