# D9. Process management and crash recovery

[Back to the decision index](../decisions.md)

Every agent, verification command, and hook process runs inside a Windows Job Object with `KILL_ON_JOB_CLOSE`, nested inside an app-level job created at startup, and spawned via .NET 11 `StartSuspended` → `AssignProcessToJobObject` → `Resume` with `KillOnParentExit` and empty `InheritedHandles` so grandchild processes cannot escape. A persistent SQLite Process Registry stores `(pid, creation_time)` to clean up surviving processes on restart without killing reused PIDs. On restart, previously running sessions become `Interrupted` (never auto-resumed), partial stream text stays marked `partial`, and unfinished verification runs become `Aborted`.
