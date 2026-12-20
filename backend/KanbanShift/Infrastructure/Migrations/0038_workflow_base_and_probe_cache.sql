-- 0038: Persist resolved base branch/SHA on ticket workflows and CLI probe cache metadata on providers.
ALTER TABLE ticket_workflow ADD COLUMN base_branch TEXT;
ALTER TABLE ticket_workflow ADD COLUMN base_sha TEXT;

ALTER TABLE providers ADD COLUMN cli_file_size INTEGER;
ALTER TABLE providers ADD COLUMN cli_mtime_ms INTEGER;
ALTER TABLE providers ADD COLUMN probe_schema_version INTEGER NOT NULL DEFAULT 0;
