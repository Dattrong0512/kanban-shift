-- R2-05: record expected Git branch on queued write sessions so launch re-validates branch after acquiring the writer lease.
ALTER TABLE agent_sessions ADD COLUMN expected_branch TEXT;
