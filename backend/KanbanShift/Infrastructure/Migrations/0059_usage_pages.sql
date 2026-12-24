CREATE INDEX ix_usage_active_time ON usage_turns(started_at, id) WHERE is_active = 1;
CREATE INDEX ix_usage_active_provider_time ON usage_turns(provider, started_at, id) WHERE is_active = 1;
CREATE INDEX ix_usage_error_time ON usage_turns(started_at, id) WHERE is_active = 1 AND status <> 'ok';
