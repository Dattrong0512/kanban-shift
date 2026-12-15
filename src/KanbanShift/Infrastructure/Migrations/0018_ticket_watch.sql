ALTER TABLE ticket_workflow ADD COLUMN auto_version INTEGER;
CREATE TABLE ticket_watch (
    ticket_id TEXT PRIMARY KEY, mode TEXT NOT NULL CHECK(mode IN ('notify','auto')),
    minutes INTEGER NOT NULL CHECK(minutes BETWEEN 1 AND 1440),
    daily_limit INTEGER NOT NULL CHECK(daily_limit BETWEEN 1 AND 20),
    next_check INTEGER NOT NULL, last_check INTEGER, outcome TEXT,
    pending_version INTEGER, ready_at INTEGER, runs INTEGER NOT NULL DEFAULT 0, day INTEGER NOT NULL DEFAULT 0
) STRICT;
CREATE INDEX ix_watch_due ON ticket_watch(next_check);
