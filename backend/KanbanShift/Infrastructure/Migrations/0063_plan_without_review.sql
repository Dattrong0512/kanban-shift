-- 0063: Plan Review is no longer a step (D11). A ticket that is there goes back to Plan and waits for the user's approval, so nothing that the
-- user or the review had not approved gets into the code. Old runs and reviews stay in the history.

-- Skipped steps: 4 was Plan Review. Skipping it meant "no approved plan needed", which is what skipping Plan (2) means now.
UPDATE ticket_workflow SET skipped_steps = (skipped_steps & ~4) | 2 WHERE (skipped_steps & 4) <> 0;

-- The plan of a ticket that is in Plan Review can be approved by the user now. The review's own findings stay readable next to it.
UPDATE plans SET status = 'approved', approved_at = COALESCE(approved_at, created_at)
WHERE status = 'draft'
    AND version = (SELECT MAX(p.version) FROM plans p WHERE p.ticket_id = plans.ticket_id)
    AND ticket_id IN (SELECT ticket_id FROM ticket_workflow WHERE col = 'planReview' AND NOT (substate = 'awaitingUser' AND reason = 'reviewQuestion'));

INSERT INTO workflow_transitions(id, ticket_id, from_col, from_substate, to_col, to_substate, reason, cause, actor, revision, at)
SELECT lower(hex(randomblob(13))), ticket_id, 'planReview', substate, 'plan', 'awaitingUser', reason, 'planReviewRemoved', 'system', revision,
    CAST(strftime('%s', 'now') AS INTEGER) * 1000
FROM ticket_workflow WHERE col = 'planReview';

UPDATE step_runs SET status = 'interrupted', outcome_code = 'planReviewRemoved', ended_at = CAST(strftime('%s', 'now') AS INTEGER) * 1000
WHERE step = 'planReview' AND status = 'running';

-- Open questions and a newer ticket version keep their own reason.
UPDATE ticket_workflow SET col = 'plan'
WHERE col = 'planReview' AND substate = 'awaitingUser' AND reason IN ('reviewQuestion', 'ticketChanged', 'approveImplementation');

UPDATE ticket_workflow SET col = 'plan', substate = 'interrupted', reason = 'appRestarted',
    detail = 'KanbanShift no longer has a Plan Review step. Retry to write the plan again.'
WHERE col = 'planReview' AND NOT EXISTS (SELECT 1 FROM plans p WHERE p.ticket_id = ticket_workflow.ticket_id AND p.status = 'approved');

UPDATE ticket_workflow SET col = 'plan', substate = 'awaitingUser', reason = 'approveImplementation', invalid_retries = 0,
    implement_source = NULL, implement_ticket_version = NULL, implement_revision = NULL, waiting = NULL, waiting_detail = NULL,
    detail = 'KanbanShift no longer reviews plans in a separate step. Read the plan, then approve it or request changes.'
WHERE col = 'planReview';

UPDATE tickets SET board_column = 'plan' WHERE board_column = 'planReview';
