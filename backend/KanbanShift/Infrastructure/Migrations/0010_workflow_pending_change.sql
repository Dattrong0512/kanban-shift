-- 0010: D23 guardrail. A new ticket version that arrives while a step runs is remembered and applied at the next step boundary.

ALTER TABLE ticket_workflow ADD COLUMN pending_ticket_version INTEGER;
