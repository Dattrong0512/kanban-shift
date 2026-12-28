-- Messages belong to a single implementation run. A new attempt has a new recipient id.
CREATE TABLE worker_mail (
    seq INTEGER PRIMARY KEY AUTOINCREMENT,
    sender TEXT NOT NULL REFERENCES step_agents(id) ON DELETE CASCADE,
    recipient TEXT NOT NULL REFERENCES step_agents(id) ON DELETE CASCADE,
    body TEXT NOT NULL CHECK(length(body) BETWEEN 1 AND 800),
    sent_at INTEGER NOT NULL,
    CHECK(sender <> recipient),
    UNIQUE(sender, recipient, body)
);
CREATE INDEX worker_mail_inbox ON worker_mail(recipient, seq);
