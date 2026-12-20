-- 0004: Tickets module (plan §6.1, D26, D30). A ticket version changes only when the requirement content hash
-- (summary, description, acceptance criteria) changes; AC keys (AC-1, AC-2, …) are stable and never reused.

CREATE TABLE tickets (
    id                     TEXT    PRIMARY KEY,
    project_id             TEXT    NOT NULL,
    issue_key              TEXT    NOT NULL,
    title                  TEXT    NOT NULL,
    type                   TEXT,
    priority               TEXT,
    labels_json            TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(labels_json)),
    jira_status            TEXT,
    jira_url               TEXT,
    board_column           TEXT    NOT NULL DEFAULT 'backlog',
    substate               TEXT,
    substate_reason        TEXT,
    current_ticket_version INTEGER NOT NULL DEFAULT 1,
    workflow_revision      INTEGER NOT NULL DEFAULT 0,
    current_plan_id        TEXT,
    workspace_id           TEXT,
    git_delivery_status    TEXT,
    ac_found               INTEGER NOT NULL DEFAULT 0 CHECK (ac_found IN (0, 1)),
    last_refreshed_at      INTEGER,
    last_activity_at       INTEGER NOT NULL,
    created_at             INTEGER NOT NULL,
    removed_at             INTEGER
) STRICT;

CREATE UNIQUE INDEX ux_tickets_project_key ON tickets(project_id, issue_key) WHERE removed_at IS NULL;
CREATE INDEX ix_tickets_project_column ON tickets(project_id, board_column) WHERE removed_at IS NULL;

CREATE TABLE ticket_snapshots (
    id              TEXT    PRIMARY KEY,
    ticket_id       TEXT    NOT NULL REFERENCES tickets(id),
    fetched_at      INTEGER NOT NULL,
    jira_updated_at TEXT,
    content_hash    TEXT    NOT NULL,
    payload_json    TEXT    NOT NULL CHECK (json_valid(payload_json))
) STRICT;

CREATE INDEX ix_ticket_snapshots_ticket ON ticket_snapshots(ticket_id, fetched_at);

CREATE TABLE ticket_versions (
    id              TEXT    PRIMARY KEY,
    ticket_id       TEXT    NOT NULL REFERENCES tickets(id),
    number          INTEGER NOT NULL,
    snapshot_id     TEXT    NOT NULL REFERENCES ticket_snapshots(id),
    prev_version_id TEXT    REFERENCES ticket_versions(id),
    status          TEXT    NOT NULL CHECK (status IN ('current', 'superseded')),
    title           TEXT    NOT NULL,
    description     TEXT    NOT NULL,
    content_hash    TEXT    NOT NULL,
    change_summary  TEXT,
    created_at      INTEGER NOT NULL,
    UNIQUE (ticket_id, number)
) STRICT;

CREATE TABLE acceptance_criteria (
    id                 TEXT    PRIMARY KEY,
    ticket_id          TEXT    NOT NULL REFERENCES tickets(id),
    ac_key             TEXT    NOT NULL,
    seq                INTEGER NOT NULL,
    source             TEXT    NOT NULL CHECK (source IN ('jira', 'proposed')),
    created_in_version INTEGER NOT NULL,
    UNIQUE (ticket_id, ac_key),
    UNIQUE (ticket_id, seq)
) STRICT;

CREATE TABLE ac_revisions (
    id                TEXT    PRIMARY KEY,
    ac_id             TEXT    NOT NULL REFERENCES acceptance_criteria(id),
    ticket_version_id TEXT    NOT NULL REFERENCES ticket_versions(id),
    position          INTEGER NOT NULL,
    text              TEXT    NOT NULL,
    normalized_hash   TEXT    NOT NULL,
    state             TEXT    NOT NULL CHECK (state IN ('active', 'modified', 'removed')),
    confirmed_at      INTEGER,
    UNIQUE (ac_id, ticket_version_id)
) STRICT;

CREATE INDEX ix_ac_revisions_version ON ac_revisions(ticket_version_id);
