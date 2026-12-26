# D9. Process management and crash recovery

[Back to the decision index](../decisions.md)

Every agent, verification command, and hook process runs inside a Windows Job Object with `KILL_ON_JOB_CLOSE`, nested inside an app-level job created at startup, and spawned via .NET 11 `StartSuspended` → `AssignProcessToJobObject` → `Resume` with `KillOnParentExit` and empty `InheritedHandles` so grandchild processes cannot escape. A persistent SQLite Process Registry stores `(pid, creation_time)` to clean up surviving processes on restart without killing reused PIDs. **Terminals of the daemon** are the exception (D41): they are not in the Job Object of the app, and the daemon ends their process trees itself. On restart the backend first takes back the terminals that still run. The other sessions that ran become `Interrupted` (never auto-resumed), partial stream text stays marked `partial`, and unfinished verification runs become `Aborted`.

**macOS** has no Job Objects. Every child leads its own session and starts suspended until `ProcessTree` follows it. Ending a tree kills its sessions, their descendants, and processes that carry its mark (`KANBANSHIFT_JOB`) after their parent ended. `ProcessGuard` does the same when KanbanShift itself is killed.
