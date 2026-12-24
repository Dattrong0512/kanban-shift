-- 0055: Steps the user chose to skip in the current pass of a ticket (D26). A bit per step: explain 1, plan 2, plan review 4,
-- implement 8, testing 16, code review 32. Moving back to a step clears its bit and the bits of all later steps.

ALTER TABLE ticket_workflow ADD COLUMN skipped_steps INTEGER NOT NULL DEFAULT 0;
