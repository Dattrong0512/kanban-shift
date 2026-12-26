CREATE TABLE review_comments (
    id TEXT PRIMARY KEY,
    ticket_id TEXT NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    path TEXT NOT NULL,
    side TEXT NOT NULL CHECK (side IN ('old', 'new')),
    line INTEGER NOT NULL,
    end_line INTEGER NOT NULL,
    snippet TEXT NOT NULL,
    context_before TEXT NOT NULL,
    context_after TEXT NOT NULL,
    body TEXT NOT NULL,
    source TEXT NOT NULL CHECK (source IN ('user', 'ai', 'remote')),
    author TEXT,
    state TEXT NOT NULL DEFAULT 'open' CHECK (state IN ('open', 'sent', 'resolved')),
    external_id TEXT,
    url TEXT,
    created_at INTEGER NOT NULL,
    sent_at INTEGER
);

CREATE INDEX ix_review_comments_ticket_id
    ON review_comments (ticket_id);

CREATE UNIQUE INDEX ux_review_comments_external_id
    ON review_comments (ticket_id, source, external_id)
    WHERE external_id IS NOT NULL;
