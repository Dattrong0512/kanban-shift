-- Record ownership before the CLI/browser can write a credential. The process
-- may exit before a new connection is saved or an old credential is deleted.
CREATE TABLE jira_credential_owners (
    owner         TEXT NOT NULL,
    connection_id TEXT NOT NULL CHECK (length(connection_id) = 26 AND connection_id NOT GLOB '*[^0-9A-Z]*'),
    kind          TEXT NOT NULL CHECK (kind IN ('jira-api-token', 'jira-oauth')),
    PRIMARY KEY (owner, connection_id)
) STRICT;
