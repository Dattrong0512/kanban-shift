-- 0047: Remember which sign-in a provider row describes (D5).
-- signin_stamp holds only the size and time of the CLI's own sign-in file, never its content.
-- quota_account and quota_since keep the usage of one account from showing under the next one.
ALTER TABLE providers ADD COLUMN signin_stamp TEXT;
ALTER TABLE providers ADD COLUMN quota_account TEXT;
ALTER TABLE providers ADD COLUMN quota_since INTEGER;
