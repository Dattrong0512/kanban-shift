-- 0048: D16 keeps only the current plan of a ticket. Removes the plans a newer one already replaced, and the plan reviews that
-- belong only to them. Kept: the last verdict and the user's answers of the current revision, which the review dialogue (D11) reads.

DELETE FROM plans
WHERE EXISTS (SELECT 1 FROM plans newer
              WHERE newer.ticket_id = plans.ticket_id AND newer.version > plans.version AND newer.status <> 'superseded');

DELETE FROM review_results
WHERE kind = 'plan'
  AND COALESCE(plan_version, 0) < (SELECT MIN(p.version) FROM plans p WHERE p.ticket_id = review_results.ticket_id)
  AND NOT (revision = (SELECT w.revision FROM ticket_workflow w WHERE w.ticket_id = review_results.ticket_id)
           AND (answers_json IS NOT NULL
                OR id = (SELECT latest.id FROM review_results latest
                         WHERE latest.ticket_id = review_results.ticket_id AND latest.kind = 'plan'
                           AND latest.effective IN ('passed', 'rejected')
                         ORDER BY latest.created_at DESC, latest.rowid DESC LIMIT 1)));
