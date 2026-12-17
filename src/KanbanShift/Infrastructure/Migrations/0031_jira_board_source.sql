-- 0031: Saved per-project Jira board source (D13, D21).

CREATE TABLE jira_board_sources (
    project_id  TEXT    PRIMARY KEY,
    project_key TEXT    NOT NULL,
    view        TEXT    NOT NULL CHECK (view IN ('activeSprint', 'backlog', 'openIssues')),
    source_url  TEXT,
    updated_at  INTEGER NOT NULL
) STRICT;
