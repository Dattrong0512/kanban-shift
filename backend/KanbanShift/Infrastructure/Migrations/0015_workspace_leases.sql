-- 0015: D17 writer lease per workspace. Every agent session that may write and every verification run holds the lease of
-- its workspace (normalized full path) while it runs. Rows belong to the KanbanShift process that took them
-- (process_id + process_started_at, like the Process Registry of D9); a restart drops the leases of a dead process.

CREATE TABLE workspace_leases (
    workspace          TEXT    PRIMARY KEY,
    holder_kind        TEXT    NOT NULL CHECK (holder_kind IN ('session', 'verification')),
    holder_id          TEXT    NOT NULL,
    ticket_id          TEXT,
    process_id         INTEGER NOT NULL,
    process_started_at INTEGER NOT NULL,
    acquired_at        INTEGER NOT NULL
) STRICT;

CREATE UNIQUE INDEX ux_workspace_leases_holder ON workspace_leases(holder_id);
