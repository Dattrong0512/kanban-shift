-- 0035: Application-wide settings (D5, D17): configurable concurrency limits for parallel agents and subscriptions.

CREATE TABLE app_settings (
    key        TEXT    PRIMARY KEY,
    value      TEXT    NOT NULL,
    updated_at INTEGER NOT NULL
) STRICT;
