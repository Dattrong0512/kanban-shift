-- D17: why a running step has not started yet (verification slot, workspace writer lease, agent session queue).
-- Cleared whenever the workflow state changes; NULL while the step really runs.
ALTER TABLE ticket_workflow ADD COLUMN waiting TEXT;
ALTER TABLE ticket_workflow ADD COLUMN waiting_detail TEXT;
