-- 0032: Repository manifest trust provenance (source_hash) and revocation state for verification commands and permission rules (D10, D15, D25).

ALTER TABLE verification_commands ADD COLUMN source_v2 TEXT NOT NULL DEFAULT 'user'
    CHECK (source_v2 IN ('detected', 'user', 'agent', 'repo'));
UPDATE verification_commands SET source_v2 = source;
ALTER TABLE verification_commands DROP COLUMN source;
ALTER TABLE verification_commands RENAME COLUMN source_v2 TO source;
ALTER TABLE verification_commands ADD COLUMN source_hash TEXT;

ALTER TABLE permission_rules ADD COLUMN source_v2 TEXT NOT NULL DEFAULT 'settings'
    CHECK (source_v2 IN ('settings', 'approval', 'repo'));
UPDATE permission_rules SET source_v2 = source;
ALTER TABLE permission_rules DROP COLUMN source;
ALTER TABLE permission_rules RENAME COLUMN source_v2 TO source;
ALTER TABLE permission_rules ADD COLUMN source_hash TEXT;
ALTER TABLE permission_rules ADD COLUMN enabled INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1));
