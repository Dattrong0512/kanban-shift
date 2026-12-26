-- 0065: a ticket needs a formal verification before Done, or the user's reason why it does not apply (D37). The FormalVerification module owns this table.

CREATE TABLE formal_waivers (
    id             TEXT    PRIMARY KEY,
    ticket_id      TEXT    NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    fingerprint    TEXT    NOT NULL,
    ticket_version INTEGER NOT NULL,
    no_rules       INTEGER NOT NULL CHECK (no_rules IN (0, 1)),
    reason         TEXT    NOT NULL,
    created_at     INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_formal_waivers_ticket ON formal_waivers(ticket_id, created_at);
