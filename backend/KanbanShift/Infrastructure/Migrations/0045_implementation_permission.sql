-- 0045: The user's standing permission to implement the plan that passes the next Plan Review (D11).
-- It is bound to one ticket version and one revision; anything that changes either clears it.
ALTER TABLE ticket_workflow ADD COLUMN implement_source TEXT CHECK(implement_source IN ('answer','autoUpdate'));
ALTER TABLE ticket_workflow ADD COLUMN implement_ticket_version INTEGER;
ALTER TABLE ticket_workflow ADD COLUMN implement_revision INTEGER;
