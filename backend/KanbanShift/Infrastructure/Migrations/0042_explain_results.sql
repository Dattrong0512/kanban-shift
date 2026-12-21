-- D16: Explain summaries and open questions stored as SQLite artifacts so they survive reload and never pollute Git.
CREATE TABLE IF NOT EXISTS explain_results (
    id TEXT PRIMARY KEY,
    step_run_id TEXT NOT NULL,
    ticket_id TEXT NOT NULL,
    ticket_version INTEGER NOT NULL,
    revision INTEGER NOT NULL,
    summary TEXT NOT NULL,
    questions_json TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(questions_json)),
    notes_json TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(notes_json)),
    created_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_explain_results_ticket ON explain_results(ticket_id, created_at DESC);
