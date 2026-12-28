-- D45: questions to the Lead of a ticket, next to its workflow. One of them is answered at a time.
CREATE TABLE lead_messages (
    id               TEXT    PRIMARY KEY,
    ticket_id        TEXT    NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    request_id       TEXT,
    text             TEXT    NOT NULL,
    state            TEXT    NOT NULL CHECK (state IN ('waiting', 'answering', 'answered', 'failed', 'interrupted')),
    answer           TEXT,
    problem          TEXT,
    session_id       TEXT,
    first_session_id TEXT,
    continued        INTEGER NOT NULL DEFAULT 0 CHECK (continued IN (0, 1)),
    agent_json       TEXT    CHECK (agent_json IS NULL OR json_valid(agent_json)),
    basis_json       TEXT    CHECK (basis_json IS NULL OR json_valid(basis_json)),
    created_at       INTEGER NOT NULL,
    answered_at      INTEGER
) STRICT;

CREATE INDEX ix_lead_messages_ticket ON lead_messages(ticket_id, created_at);
CREATE INDEX ix_lead_messages_session ON lead_messages(session_id);
CREATE INDEX ix_lead_messages_first_session ON lead_messages(first_session_id) WHERE first_session_id IS NOT NULL;
CREATE UNIQUE INDEX ux_lead_messages_request ON lead_messages(ticket_id, request_id) WHERE request_id IS NOT NULL;
CREATE UNIQUE INDEX ux_lead_messages_answering ON lead_messages(ticket_id) WHERE state = 'answering';

-- A change the Lead proposes. Only the user's decision moves it on, and it counts only for the work it was written for.
CREATE TABLE lead_proposals (
    id               TEXT    PRIMARY KEY,
    message_id       TEXT    NOT NULL UNIQUE REFERENCES lead_messages(id) ON DELETE CASCADE,
    ticket_id        TEXT    NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    kind             TEXT    NOT NULL CHECK (kind IN ('code', 'scope')),
    summary          TEXT    NOT NULL,
    instructions     TEXT    NOT NULL,
    impact           TEXT    NOT NULL,
    unchanged        TEXT    NOT NULL,
    basis_json       TEXT    NOT NULL CHECK (json_valid(basis_json)),
    content_hash     TEXT    NOT NULL,
    state            TEXT    NOT NULL CHECK (state IN ('pending', 'approved', 'waitingSafePoint', 'applied', 'failed', 'rejected', 'expired', 'stale')),
    problem          TEXT,
    decided_by       TEXT,
    created_at       INTEGER NOT NULL,
    expires_at       INTEGER NOT NULL,
    decided_at       INTEGER,
    applied_at       INTEGER,
    applied_revision INTEGER
) STRICT;

CREATE INDEX ix_lead_proposals_ticket ON lead_proposals(ticket_id, created_at);
CREATE UNIQUE INDEX ux_lead_proposals_applying ON lead_proposals(ticket_id) WHERE state = 'waitingSafePoint';

-- What happened to a proposal, oldest first. Rows are only added.
CREATE TABLE lead_proposal_events (
    id          TEXT    PRIMARY KEY,
    proposal_id TEXT    NOT NULL REFERENCES lead_proposals(id) ON DELETE CASCADE,
    type        TEXT    NOT NULL,
    actor       TEXT    NOT NULL CHECK (actor IN ('user', 'lead', 'system')),
    detail      TEXT,
    at          INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_lead_proposal_events ON lead_proposal_events(proposal_id, at);
CREATE UNIQUE INDEX ux_lead_proposal_applied ON lead_proposal_events(proposal_id) WHERE type = 'applied';
