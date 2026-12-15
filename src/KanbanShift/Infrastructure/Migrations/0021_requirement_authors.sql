ALTER TABLE jira_connections ADD COLUMN requirement_authors TEXT NOT NULL DEFAULT '[]' CHECK(json_valid(requirement_authors));
