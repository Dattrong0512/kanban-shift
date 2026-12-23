-- 0049: The approval level the user chose for a ticket (D15). It applies to the ticket's chat and to its later write steps,
-- before the project's default level.

CREATE TABLE ticket_approval_modes (
    ticket_id     TEXT    NOT NULL PRIMARY KEY,
    approval_mode TEXT    NOT NULL CHECK (approval_mode IN ('ask', 'autoEdits', 'fullAccess')),
    updated_at    INTEGER NOT NULL
) STRICT;
