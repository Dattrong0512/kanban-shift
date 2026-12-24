CREATE TABLE outbox_receipts (
    outbox_id INTEGER NOT NULL REFERENCES outbox(id) ON DELETE CASCADE,
    handler TEXT NOT NULL,
    PRIMARY KEY(outbox_id, handler)
) STRICT;

CREATE INDEX ix_outbox_delivered ON outbox(dispatched_at)
WHERE dispatched_at IS NOT NULL;
