-- 0002: Projects module (plan §6, §13). Removing a project is a soft delete; source files are never touched.

CREATE TABLE projects (
    id                  TEXT    PRIMARY KEY,
    name                TEXT    NOT NULL,
    repo_path           TEXT    NOT NULL,
    default_base_branch TEXT,
    in_synced_folder    INTEGER NOT NULL DEFAULT 0 CHECK (in_synced_folder IN (0, 1)),
    settings_json       TEXT    NOT NULL DEFAULT '{}' CHECK (json_valid(settings_json)),
    created_at          INTEGER NOT NULL,
    last_opened_at      INTEGER,
    removed_at          INTEGER
) STRICT;

-- One active project per repository path (Windows paths are case-insensitive).
CREATE UNIQUE INDEX ux_projects_active_path ON projects(repo_path COLLATE NOCASE) WHERE removed_at IS NULL;
