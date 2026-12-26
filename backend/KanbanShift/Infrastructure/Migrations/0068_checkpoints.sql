CREATE TABLE checkpoints (
    id TEXT PRIMARY KEY,
    ticket_id TEXT NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    workspace TEXT NOT NULL,
    commit_sha TEXT NOT NULL,
    tree TEXT NOT NULL,
    reason TEXT NOT NULL,
    label TEXT,
    files INTEGER NOT NULL,
    additions INTEGER NOT NULL,
    deletions INTEGER NOT NULL,
    created_at INTEGER NOT NULL
);

CREATE INDEX ix_checkpoints_ticket_created_at
    ON checkpoints (ticket_id, created_at DESC);
