-- 0056: Browser QA tests several applications of a project, each with its own accounts and parameters (D36).
-- Passwords and secret values are in Windows Credential Manager. secret_id is only the reference.

CREATE TABLE qa_applications (
    id                 TEXT    PRIMARY KEY,
    project_id         TEXT    NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
    name               TEXT    NOT NULL COLLATE NOCASE,
    working_directory  TEXT    NOT NULL,
    start_command      TEXT    NOT NULL,
    url                TEXT    NOT NULL,
    login_path         TEXT,
    time_limit_minutes INTEGER NOT NULL,
    approved_at        INTEGER NOT NULL,
    created_at         INTEGER NOT NULL,
    UNIQUE (project_id, name)
) STRICT;

CREATE TABLE qa_accounts (
    id             TEXT    PRIMARY KEY,
    application_id TEXT    NOT NULL REFERENCES qa_applications(id) ON DELETE CASCADE,
    name           TEXT    NOT NULL COLLATE NOCASE,
    username       TEXT    NOT NULL,
    role           TEXT    NOT NULL,
    secret_id      TEXT,
    sort           INTEGER NOT NULL,
    UNIQUE (application_id, name)
) STRICT;

CREATE TABLE qa_parameters (
    id             TEXT    PRIMARY KEY,
    application_id TEXT    NOT NULL REFERENCES qa_applications(id) ON DELETE CASCADE,
    key            TEXT    NOT NULL COLLATE NOCASE,
    value          TEXT,
    secret_id      TEXT,
    sort           INTEGER NOT NULL,
    UNIQUE (application_id, key),
    CHECK ((value IS NULL) <> (secret_id IS NULL))
) STRICT;

-- The one application a project could have until now keeps its settings and its approval.
INSERT INTO qa_applications(id, project_id, name, working_directory, start_command, url, time_limit_minutes, approved_at, created_at)
SELECT project_id, project_id, 'App', '', start_command, url, time_limit_minutes, approved_at, approved_at FROM qa_settings;

DROP TABLE qa_settings;

-- What a run covered, by name, so an old run stays readable after an application changes.
ALTER TABLE qa_runs ADD COLUMN scope_json TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(scope_json));
ALTER TABLE qa_runs ADD COLUMN instructions TEXT;
ALTER TABLE qa_bugs ADD COLUMN place TEXT;
