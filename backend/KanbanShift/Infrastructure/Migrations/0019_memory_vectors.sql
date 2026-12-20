CREATE TABLE embedding_profiles(
 project_id TEXT PRIMARY KEY, provider TEXT NOT NULL CHECK(provider IN ('local','openai','none')),
 endpoint TEXT, model TEXT NOT NULL
) STRICT;
CREATE TABLE memory_vectors(
 memory_id TEXT PRIMARY KEY REFERENCES memories(id), body_hash TEXT NOT NULL, model TEXT NOT NULL,
 dimensions INTEGER NOT NULL, embedding BLOB NOT NULL
) STRICT;
