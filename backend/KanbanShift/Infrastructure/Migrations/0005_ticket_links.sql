-- 0005: related issues (parent, sub-tasks, issue links) and the Jira comment count, refreshed on every import/refresh.
-- They are context, not requirements: changing them never creates a ticket version.

ALTER TABLE tickets ADD COLUMN links_json TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(links_json));
ALTER TABLE tickets ADD COLUMN comment_count INTEGER NOT NULL DEFAULT 0;
