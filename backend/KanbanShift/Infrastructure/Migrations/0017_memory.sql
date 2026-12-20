CREATE TABLE memories (
    id TEXT PRIMARY KEY, project_id TEXT NOT NULL, body TEXT NOT NULL, body_hash TEXT NOT NULL,
    kind TEXT NOT NULL, state TEXT NOT NULL CHECK(state IN ('candidate','verified','archived')),
    revision INTEGER NOT NULL, updated_at INTEGER NOT NULL, merged_into TEXT REFERENCES memories(id),
    UNIQUE(project_id,body_hash)
) STRICT;
CREATE TABLE memory_sources (
    memory_id TEXT NOT NULL REFERENCES memories(id), run_id TEXT NOT NULL, ticket_id TEXT NOT NULL,
    ticket_version INTEGER NOT NULL, workflow_revision INTEGER NOT NULL, evidence TEXT NOT NULL, files TEXT NOT NULL,
    PRIMARY KEY(memory_id,run_id)
) STRICT;
CREATE TABLE memory_versions (
    memory_id TEXT NOT NULL REFERENCES memories(id), revision INTEGER NOT NULL, body TEXT NOT NULL,
    state TEXT NOT NULL, changed_at INTEGER NOT NULL, PRIMARY KEY(memory_id,revision)
) STRICT;
CREATE VIRTUAL TABLE memory_fts USING fts5(body, body_folded, tokenize='unicode61 remove_diacritics 0');
CREATE INDEX ix_memories_project ON memories(project_id,state,updated_at);
CREATE TRIGGER memory_insert AFTER INSERT ON memories BEGIN
  INSERT INTO memory_versions VALUES(new.id,new.revision,new.body,new.state,new.updated_at);
END;
CREATE TRIGGER memory_update AFTER UPDATE ON memories BEGIN
  INSERT INTO memory_versions VALUES(new.id,new.revision,new.body,new.state,new.updated_at);
END;
