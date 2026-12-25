-- The agent that tested. Empty for runs from before it could be chosen: those used Claude Code.
ALTER TABLE qa_runs ADD COLUMN provider TEXT NOT NULL DEFAULT 'claudeCode';
