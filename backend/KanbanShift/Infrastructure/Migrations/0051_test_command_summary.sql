-- 0051: What a command's report said: totals before any limit, browsers, and notes such as "video is off" (D34). Null = no report.
ALTER TABLE test_command_results ADD COLUMN tests_json TEXT CHECK (tests_json IS NULL OR json_valid(tests_json));
