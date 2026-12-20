-- D24 resume: a rerun of a step can continue the previous run's agent session, so several runs may share one session.
DROP INDEX ux_step_runs_session;
CREATE INDEX ix_step_runs_session ON step_runs(session_id) WHERE session_id IS NOT NULL;

-- brief stays the full brief of the run. brief_sections_json is that brief split into named sections, used to compute the
-- next delta. brief_delta is the message actually sent when the run resumed an existing session (NULL: the full brief was sent).
ALTER TABLE step_runs ADD COLUMN brief_sections_json TEXT CHECK (brief_sections_json IS NULL OR json_valid(brief_sections_json));
ALTER TABLE step_runs ADD COLUMN brief_delta TEXT;
