-- 0013: D15 permission policy. User rules per project (ticket_id NULL) or per ticket, from Settings or from an approval
-- card ("Allow for this ticket / for project"). Built-in tiers (always denied, automatically allowed) live in code.

CREATE TABLE permission_rules (
    id         TEXT    PRIMARY KEY,
    project_id TEXT    NOT NULL,
    ticket_id  TEXT,
    kind       TEXT    NOT NULL CHECK (kind IN ('command', 'tool')),
    pattern    TEXT    NOT NULL CHECK (length(pattern) BETWEEN 1 AND 500),
    decision   TEXT    NOT NULL CHECK (decision IN ('allow', 'deny')),
    source     TEXT    NOT NULL CHECK (source IN ('settings', 'approval')),
    created_at INTEGER NOT NULL
) STRICT;

CREATE UNIQUE INDEX ux_permission_rules ON permission_rules(project_id, coalesce(ticket_id, ''), kind, pattern, decision);

-- Audit: who decided (user or policy), how far an allow reaches, and the policy's reason.
ALTER TABLE approval_requests ADD COLUMN decision_scope TEXT CHECK (decision_scope IS NULL OR decision_scope IN ('once', 'ticket', 'project'));
ALTER TABLE approval_requests ADD COLUMN policy_reason TEXT;
