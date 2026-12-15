-- 0016: D26 Git delivery status of a ticket's workspace, shown on Done cards. Information only, never a workflow state.
-- NULL = not checked yet or nothing to deliver.

ALTER TABLE ticket_workflow ADD COLUMN delivery TEXT CHECK (delivery IS NULL OR delivery IN ('uncommitted', 'committed', 'pushed'));
