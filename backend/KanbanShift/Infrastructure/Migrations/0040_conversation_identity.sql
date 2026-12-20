-- Keep the richest transcript, with recency as a deterministic tie-breaker.
-- Cascading deletes also remove obsolete FTS rows through the existing triggers.
UPDATE conversations SET cli_session_id = NULL WHERE trim(cli_session_id) = '';

WITH ranked AS (
    SELECT c.id, row_number() OVER (
        PARTITION BY project_id, provider, cli_session_id
        ORDER BY (SELECT count(*) FROM conversation_turns WHERE conversation_id = c.id) DESC,
                 updated_at DESC, c.id DESC
    ) AS position
    FROM conversations c WHERE cli_session_id IS NOT NULL
)
DELETE FROM conversations WHERE id IN (SELECT id FROM ranked WHERE position > 1);

UPDATE conversations SET source_key = 'cli:' || provider || ':' || cli_session_id
WHERE source = 'terminal' AND cli_session_id IS NOT NULL;

DROP INDEX ix_conversations_cli_session;
CREATE UNIQUE INDEX ux_conversations_cli_session ON conversations(project_id, provider, cli_session_id)
WHERE cli_session_id IS NOT NULL;
