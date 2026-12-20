-- 0039: Memory recall tracking and redacted conversation search index (D22, Q1).
-- Owned strictly by Modules/Memory (D21).

ALTER TABLE memory_sources ADD COLUMN workflow_step TEXT;

CREATE TABLE memory_recalls (
    id          TEXT    PRIMARY KEY,
    memory_id   TEXT    NOT NULL REFERENCES memories(id) ON DELETE CASCADE,
    ticket_id   TEXT    NOT NULL,
    recalled_at INTEGER NOT NULL
) STRICT;

CREATE INDEX ix_memory_recalls_memory ON memory_recalls(memory_id, recalled_at DESC);
CREATE INDEX ix_memory_recalls_ticket ON memory_recalls(ticket_id, recalled_at DESC);

CREATE TABLE project_memory_settings (
    project_id                    TEXT    PRIMARY KEY,
    conversation_indexing_enabled INTEGER NOT NULL DEFAULT 1 CHECK (conversation_indexing_enabled IN (0, 1)),
    updated_at                    INTEGER NOT NULL
) STRICT;

CREATE TABLE conversations (
    id                 TEXT    PRIMARY KEY,
    project_id         TEXT    NOT NULL,
    source             TEXT    NOT NULL CHECK (source IN ('terminal', 'workflow')),
    source_key         TEXT,
    provider           TEXT    NOT NULL,
    cli_session_id     TEXT,
    ticket_id          TEXT,
    ticket_key         TEXT,
    workflow_step      TEXT,
    transcript_path    TEXT,
    started_at         INTEGER NOT NULL,
    updated_at         INTEGER NOT NULL,
    indexed_offset     INTEGER NOT NULL DEFAULT 0,
    transcript_missing INTEGER NOT NULL DEFAULT 0 CHECK (transcript_missing IN (0, 1))
) STRICT;

CREATE INDEX ix_conversations_project ON conversations(project_id, updated_at DESC);
CREATE INDEX ix_conversations_ticket ON conversations(project_id, ticket_id, updated_at DESC);
CREATE UNIQUE INDEX ux_conversations_source_key ON conversations(project_id, source_key) WHERE source_key IS NOT NULL;
CREATE INDEX ix_conversations_cli_session ON conversations(project_id, provider, cli_session_id) WHERE cli_session_id IS NOT NULL;

CREATE TABLE conversation_turns (
    id              TEXT    PRIMARY KEY,
    conversation_id TEXT    NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
    seq             INTEGER NOT NULL,
    role            TEXT    NOT NULL CHECK (role IN ('user', 'assistant', 'tool')),
    at              INTEGER NOT NULL,
    text            TEXT    NOT NULL,
    folded_text     TEXT    NOT NULL,
    UNIQUE (conversation_id, seq)
) STRICT;

CREATE INDEX ix_conversation_turns_conv ON conversation_turns(conversation_id, seq);

CREATE VIRTUAL TABLE conversation_turns_fts USING fts5(
    text,
    folded_text,
    content='conversation_turns',
    content_rowid='rowid',
    tokenize='unicode61 remove_diacritics 0'
);

CREATE TRIGGER trg_conversation_turns_ai AFTER INSERT ON conversation_turns BEGIN
    INSERT INTO conversation_turns_fts(rowid, text, folded_text)
    VALUES (new.rowid, new.text, new.folded_text);
END;

CREATE TRIGGER trg_conversation_turns_ad AFTER DELETE ON conversation_turns BEGIN
    INSERT INTO conversation_turns_fts(conversation_turns_fts, rowid, text, folded_text)
    VALUES ('delete', old.rowid, old.text, old.folded_text);
END;

CREATE TRIGGER trg_conversation_turns_au AFTER UPDATE ON conversation_turns BEGIN
    INSERT INTO conversation_turns_fts(conversation_turns_fts, rowid, text, folded_text)
    VALUES ('delete', old.rowid, old.text, old.folded_text);
    INSERT INTO conversation_turns_fts(rowid, text, folded_text)
    VALUES (new.rowid, new.text, new.folded_text);
END;
