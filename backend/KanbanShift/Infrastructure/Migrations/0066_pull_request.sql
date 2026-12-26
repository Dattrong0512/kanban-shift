-- 0066: Provider and host metadata for GitHub and GitLab pull/merge requests.
ALTER TABLE ticket_pull_requests ADD COLUMN provider TEXT NOT NULL DEFAULT 'github';
ALTER TABLE ticket_pull_requests ADD COLUMN host TEXT NOT NULL DEFAULT 'github.com';
