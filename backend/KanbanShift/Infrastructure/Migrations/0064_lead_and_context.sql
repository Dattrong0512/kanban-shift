-- 0064: One Lead per ticket (D39) and the facts that agents share (D40).

-- Workflow: every change of the Lead's provider, model or effort. A change is pending until the first turn with it succeeds. When that turn
-- fails, the Lead goes back to what worked before. busy_with: the chat session
-- that worked at the time of the change. Its turn still uses the old agent.
CREATE TABLE lead_switches (
    id          TEXT    PRIMARY KEY,
    ticket_id   TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    from_json   TEXT    NOT NULL CHECK (json_valid(from_json)),
    to_json     TEXT    NOT NULL CHECK (json_valid(to_json)),
    status      TEXT    NOT NULL CHECK (status IN ('pending', 'applied', 'failed', 'replaced')),
    detail      TEXT,
    busy_with   TEXT,
    created_at  INTEGER NOT NULL,
    settled_at  INTEGER
) STRICT;

CREATE INDEX ix_lead_switches_ticket ON lead_switches(ticket_id, created_at DESC);
CREATE UNIQUE INDEX ux_lead_switches_pending ON lead_switches(ticket_id) WHERE status = 'pending';

-- Which provider, model and effort a run used. Empty for older runs.
ALTER TABLE step_runs ADD COLUMN agent_json TEXT CHECK (agent_json IS NULL OR json_valid(agent_json));

-- A review does not continue the session of another reviewer.
ALTER TABLE ticket_workflow ADD COLUMN reviewer_changed_at INTEGER;

-- Workflow: decisions, contracts, limits and progress. They belong to the ticket and not to a provider or a conversation. A new version
-- replaces the older one of the same topic; both stay readable.
CREATE TABLE ticket_context (
    id             TEXT    PRIMARY KEY,
    ticket_id      TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    kind           TEXT    NOT NULL CHECK (kind IN ('decision', 'interface', 'constraint', 'completed', 'unresolved', 'next', 'evidence')),
    topic          TEXT    NOT NULL COLLATE NOCASE,
    version        INTEGER NOT NULL,
    content        TEXT    NOT NULL,
    reason         TEXT,
    author         TEXT    NOT NULL,
    step_run_id    TEXT,
    revision       INTEGER NOT NULL,
    ticket_version INTEGER NOT NULL,
    created_at     INTEGER NOT NULL,
    replaced_at    INTEGER,
    UNIQUE (ticket_id, kind, topic, version)
) STRICT;

CREATE INDEX ix_ticket_context_current ON ticket_context(ticket_id, kind) WHERE replaced_at IS NULL;

-- Sessions: the Lead's conversation goes on in later steps and in the chat.
CREATE INDEX ix_agent_sessions_lead ON agent_sessions(ticket_id, provider_kind) WHERE cli_session_id IS NOT NULL AND step_group IS NULL;
