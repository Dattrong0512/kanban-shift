# Performance budget

`tools/release/measure.ps1` measures a built `kanban-shift.exe` and fails when any value is over budget. The release
workflow runs it on every tag and attaches the result to the release as `perf.json`.

```powershell
pwsh tools/release/package.ps1 -Version 0.1.0
pwsh tools/release/measure.ps1 -Exe dist/kanban-shift-0.1.0-win-x64.exe
```

Each run uses its own data folder, instance name and native-extraction folder, so it never touches a KanbanShift that is
already running.

## Budget

| Measure | Budget | What it means |
|---|---|---|
| Exe size | ≤ 130 MB | Single-file, uncompressed, not ReadyToRun (D31). PoC baseline without business logic: ~107 MB |
| Cold start | ≤ 5 s | First start: native SQLite unpacked to a fresh folder, empty database, all migrations applied |
| Warm start | ≤ 2 s | Median of later starts, until the server is listening on `127.0.0.1` |
| Idle working set | ≤ 150 MB | After 15 s idle with no agent running (M1 acceptance) |
| Idle private bytes | ≤ 100 MB | Same moment |
| Stop | ≤ 5 s | `kanban-shift stop` until the process has exited |

Cold start has a wide margin because on a clean machine Defender scans the exe and the unpacked DLL on first start; the
clean-machine smoke test ([smoke-test.md](smoke-test.md)) records that number separately.

## Baseline (0.1.0-rc.1)

Developer machine, Windows 11 x64, 2026-12-15:

| Measure | Value |
|---|---|
| Exe size | 112.0 MB (zip 49.9 MB) |
| Cold start | 522 ms |
| Warm start | 641 ms |
| Idle working set | 73.4 MB |
| Idle private bytes | 27.1 MB |
| Stop | 459 ms |

Cold start was not slower than warm start on this machine. The clean-machine smoke test records the first-start number
with a fresh Defender scan.
