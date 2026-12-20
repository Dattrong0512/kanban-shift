-- 0030: Record the workflow step on agent_sessions so MCP grants stay scoped to the step across queueing and resume (D24).
ALTER TABLE agent_sessions ADD COLUMN workflow_step TEXT;
