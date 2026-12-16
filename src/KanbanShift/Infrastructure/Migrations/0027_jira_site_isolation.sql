-- 0027: record the Jira cloud id on imported tickets so switching the active Atlassian site
-- cannot silently overwrite an existing ticket with an unrelated issue sharing the same key (F-09, D13).

ALTER TABLE tickets ADD COLUMN jira_cloud_id TEXT;
