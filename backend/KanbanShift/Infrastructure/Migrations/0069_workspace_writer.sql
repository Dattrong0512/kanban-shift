-- 0069: D43: one writer per workspace. The Workflow module owns both tables.

-- The code when the user took over, so that Resume knows whether the chat changed it.
CREATE TABLE workflow_pauses (
    ticket_id   TEXT    PRIMARY KEY REFERENCES tickets(id) ON DELETE CASCADE,
    fingerprint TEXT,
    paused_at   INTEGER NOT NULL
) STRICT;

-- Messages that need to write while the workflow does. 'asking' waits for the user's choice, 'queued' for the end of the workflow.
CREATE TABLE chat_requests (
    id         TEXT    PRIMARY KEY,
    ticket_id  TEXT    NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    text       TEXT    NOT NULL,
    state      TEXT    NOT NULL CHECK (state IN ('asking', 'queued')),
    problem    TEXT,
    created_at INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_chat_requests_ticket ON chat_requests(ticket_id, created_at);
