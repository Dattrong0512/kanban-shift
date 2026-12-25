CREATE TABLE ticket_pull_requests (
    ticket_id TEXT NOT NULL REFERENCES tickets(id) ON DELETE CASCADE,
    project_id TEXT NOT NULL,
    branch TEXT NOT NULL,
    repository TEXT NOT NULL,
    snapshot TEXT NOT NULL,
    failures INTEGER NOT NULL,
    next_poll INTEGER,
    PRIMARY KEY(ticket_id, branch)
);
CREATE INDEX ix_pull_requests_due ON ticket_pull_requests(next_poll) WHERE next_poll IS NOT NULL;
