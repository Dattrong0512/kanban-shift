-- 0070: D42: the terminal of a chat. The chat and the terminal show the same running CLI.
ALTER TABLE terminal_sessions ADD COLUMN chat_session_id TEXT;
