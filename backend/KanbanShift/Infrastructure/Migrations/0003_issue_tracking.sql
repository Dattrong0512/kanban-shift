-- 0003: IssueTracking module (plan §6.1, D13, D30). Secrets live in Windows Credential Manager; this table keeps
-- only the reference. scope 'global' = the Atlassian sign-in (one per install in Phase 1);
-- scope 'project' = per-project Jira settings (project key, AC source).

CREATE TABLE jira_connections (
    id               TEXT    PRIMARY KEY,
    scope            TEXT    NOT NULL CHECK (scope IN ('global', 'project')),
    project_id       TEXT,
    site_url         TEXT,
    cloud_id         TEXT,
    auth_kind        TEXT    CHECK (auth_kind IN ('oauth', 'apiToken')),
    credential_ref   TEXT,
    account_email    TEXT,
    sites_json       TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(sites_json)),
    jira_project_key TEXT,
    ac_source_json   TEXT    NOT NULL DEFAULT '{"kind":"heading"}' CHECK (json_valid(ac_source_json)),
    status           TEXT    NOT NULL DEFAULT 'connected' CHECK (status IN ('connected', 'error')),
    status_detail    TEXT,
    created_at       INTEGER NOT NULL,
    updated_at       INTEGER NOT NULL,
    last_tested_at   INTEGER,
    CHECK ((scope = 'global' AND project_id IS NULL) OR (scope = 'project' AND project_id IS NOT NULL))
) STRICT;

CREATE UNIQUE INDEX ux_jira_connections_global ON jira_connections(scope) WHERE scope = 'global';
CREATE UNIQUE INDEX ux_jira_connections_project ON jira_connections(project_id) WHERE scope = 'project';
