-- 0036: Per-project switchable built-in D15 permission rules (structured runs; all enabled by default).
-- Missing rows default to enabled = 1. Owned by Sessions (D21).

CREATE TABLE project_builtin_permissions (
    project_id TEXT    NOT NULL,
    rule_id    TEXT    NOT NULL,
    enabled    INTEGER NOT NULL CHECK (enabled IN (0, 1)),
    updated_at INTEGER NOT NULL,
    PRIMARY KEY (project_id, rule_id)
) STRICT;
