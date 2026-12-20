-- 0034: Model and reasoning effort chosen at Start for the code agent and the review agent; NULL = the CLI's default.
ALTER TABLE ticket_workflow ADD COLUMN code_model TEXT;
ALTER TABLE ticket_workflow ADD COLUMN code_effort TEXT;
ALTER TABLE ticket_workflow ADD COLUMN review_model TEXT;
ALTER TABLE ticket_workflow ADD COLUMN review_effort TEXT;
