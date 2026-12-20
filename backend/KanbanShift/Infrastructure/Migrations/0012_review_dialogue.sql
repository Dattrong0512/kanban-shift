-- 0012: D11 review dialogue. Stable finding ids answered by the producer (fixed / wont_fix) and re-checked by the next review
-- (resolved / still_open / accepted); reviewer questions and agent disagreements wait for the user's answers.
-- Columns only: rebuilding review_results would cascade-delete finding_marks.

ALTER TABLE review_results ADD COLUMN followups_json TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(followups_json));
ALTER TABLE review_results ADD COLUMN questions_json TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(questions_json));
ALTER TABLE review_results ADD COLUMN answers_json TEXT CHECK (answers_json IS NULL OR json_valid(answers_json));
ALTER TABLE step_runs ADD COLUMN open_findings_json TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(open_findings_json));
ALTER TABLE step_runs ADD COLUMN finding_responses_json TEXT CHECK (finding_responses_json IS NULL OR json_valid(finding_responses_json));
