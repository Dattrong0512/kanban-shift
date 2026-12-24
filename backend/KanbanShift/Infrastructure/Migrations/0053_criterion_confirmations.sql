-- 0053: The user's own check of an acceptance criterion (D35). It counts only for this ticket version and this exact code.
CREATE TABLE criterion_confirmations (
    ticket_id      TEXT    NOT NULL REFERENCES ticket_workflow(ticket_id) ON DELETE CASCADE,
    criterion_id   TEXT    NOT NULL,
    ticket_version INTEGER NOT NULL,
    fingerprint    TEXT    NOT NULL,
    confirmed_at   INTEGER NOT NULL,
    PRIMARY KEY (ticket_id, criterion_id)
) STRICT;
