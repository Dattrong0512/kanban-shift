-- 0006: Providers (plan §6.1, §8, D4, D5). Login state is read with the CLIs' own commands; KanbanShift never reads
-- their credential files. API keys of api-key profiles live in Credential Manager (credential_ref only here).

CREATE TABLE providers (
    kind            TEXT    PRIMARY KEY CHECK (kind IN ('claudeCode', 'codex')),
    executable_path TEXT,
    path_override   TEXT,
    version         TEXT,
    detected_at     INTEGER,
    auth_state      TEXT    NOT NULL DEFAULT 'unknown' CHECK (auth_state IN ('unknown', 'loggedOut', 'loggedIn', 'expired')),
    auth_method     TEXT,
    auth_plan       TEXT,
    auth_account    TEXT,
    auth_detail     TEXT,
    auth_checked_at INTEGER,
    models_json     TEXT    NOT NULL DEFAULT '[]' CHECK (json_valid(models_json)),
    sandbox_status  TEXT
) STRICT;

CREATE TABLE provider_profiles (
    id             TEXT    PRIMARY KEY,
    provider_kind  TEXT    NOT NULL CHECK (provider_kind IN ('claudeCode', 'codex')),
    name           TEXT    NOT NULL,
    auth_mode      TEXT    NOT NULL CHECK (auth_mode IN ('subscription', 'apiKey')),
    credential_ref TEXT,
    default_model  TEXT,
    is_default     INTEGER NOT NULL DEFAULT 0 CHECK (is_default IN (0, 1)),
    created_at     INTEGER NOT NULL,
    UNIQUE (provider_kind, name)
) STRICT;

CREATE UNIQUE INDEX ux_provider_profiles_default ON provider_profiles(provider_kind) WHERE is_default = 1;
