-- 0014: D5 subscription quota as last reported by the CLI (normalized JSON, see ProviderQuotaDto).
ALTER TABLE providers ADD COLUMN quota_json TEXT CHECK (quota_json IS NULL OR json_valid(quota_json));
