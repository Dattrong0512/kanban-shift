-- 0029: Allow Gemini CLI (ACP) as a workflow code and review provider on ticket_workflow.
ALTER TABLE ticket_workflow ADD COLUMN code_provider_v2 TEXT
    CHECK (code_provider_v2 IS NULL OR code_provider_v2 IN ('claudeCode', 'codex', 'geminiCli'));
UPDATE ticket_workflow SET code_provider_v2 = code_provider;
ALTER TABLE ticket_workflow DROP COLUMN code_provider;
ALTER TABLE ticket_workflow RENAME COLUMN code_provider_v2 TO code_provider;

ALTER TABLE ticket_workflow ADD COLUMN review_provider_v2 TEXT
    CHECK (review_provider_v2 IS NULL OR review_provider_v2 IN ('claudeCode', 'codex', 'geminiCli'));
UPDATE ticket_workflow SET review_provider_v2 = review_provider;
ALTER TABLE ticket_workflow DROP COLUMN review_provider;
ALTER TABLE ticket_workflow RENAME COLUMN review_provider_v2 TO review_provider;
