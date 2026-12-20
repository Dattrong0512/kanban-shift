CREATE TABLE automation_rules (
  id TEXT PRIMARY KEY, owner TEXT NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('hook','skill','mcp')),
  name TEXT NOT NULL COLLATE NOCASE, definition TEXT NOT NULL CHECK(json_valid(definition)),
  version INTEGER NOT NULL, trusted_hash TEXT, enabled INTEGER NOT NULL, updated_at INTEGER NOT NULL,
  UNIQUE(owner,kind,name)
) STRICT;
CREATE TABLE hook_runs (
  id TEXT PRIMARY KEY, project TEXT NOT NULL, ticket TEXT NOT NULL,
  name TEXT NOT NULL, event TEXT NOT NULL, version INTEGER NOT NULL, status TEXT NOT NULL,
  output TEXT NOT NULL, at INTEGER NOT NULL
) STRICT;
CREATE INDEX ix_hook_recent ON hook_runs(project,at);
