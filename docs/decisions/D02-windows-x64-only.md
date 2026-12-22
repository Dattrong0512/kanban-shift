# D2. Windows x64 only

[Back to the decision index](../decisions.md)

KanbanShift targets Windows x64 only (`kanban-shift.exe`, self-contained single-file) and uses native Windows primitives directly: Job Objects, Windows Credential Manager, Named Mutex, and Named Pipe. Linux, macOS, and Windows ARM64 support are deferred. Interfaces exist only at true multi-implementation seams (provider adapters, issue tracker adapters), not around Windows process management.
