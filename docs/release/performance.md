# Performance budget

`tools/release/measure.ps1` measures the Windows installer and the backend inside it, and fails when any value is over budget. The release
workflow runs it on every tag and attaches the result to the release as `perf.json`.

```powershell
pwsh tools/release/package.ps1 -Version 0.0.1
pwsh tools/release/measure.ps1
```

Both scripts also run under Windows PowerShell 5.1 (`powershell -ExecutionPolicy Bypass -File ...`). Each run uses its
own data folder, instance name and native-extraction folder, so it never touches a KanbanShift that is already running.

## Budget

| Measure | Budget | What it means |
|---|---|---|
| Installer size | ≤ 205 MB | Electron, backend, terminal daemon, Node, Playwright CLI and Z3, compressed (D31, D41). 0.13.0: 198 MB |
| Backend size | ≤ 170 MB | Single-file, uncompressed, ReadyToRun (D31) |
| Cold start | ≤ 5 s | First start: native SQLite unpacked to a fresh folder, empty database, all migrations applied |
| Warm start | ≤ 2 s | Median of later starts, until the server is listening on `127.0.0.1` |
| Idle working set | ≤ 150 MB | After 15 s idle with no agent running (M1 acceptance) |
| Idle private bytes | ≤ 100 MB | Same moment |
| Stop | ≤ 5 s | `kanban-shift stop` until the process has exited |

Cold start has a wide margin because on a clean machine Defender scans the exe and the unpacked DLL on first start; the
optional clean-machine smoke test ([smoke-test.md](smoke-test.md)) records that number separately.

## Desktop (2026-12-26)

Same machine as below, first build of KanbanShift Desktop.

| Measure | Value |
|---|---|
| Installer | 188 MB |
| Backend | 160 MB, 12 MB more than before: the Monaco editor with its language workers, and the workspace |
| Cold start | 1.6 s |
| Warm start | 1.2 s |
| Idle working set / private bytes | 100 MB / 40 MB |
| Stop | 0.7 s |

## Start time (2026-12-25)

Same machine as below. Without ReadyToRun and compile-time endpoints a warm start had grown to 3.3 s, over its budget.

| Build | Warm start | Exe |
|---|---|---|
| Before | 3.3 s | 126 MB |
| Endpoints compiled at build time | 2.0 s | 126 MB |
| And ReadyToRun (current) | 1.5 s | 148 MB |
| And a composite image | 0.9 s | 194 MB |

## Baseline (0.1.0-rc.1, updated 2026-12-16)

Developer machine, Windows 11 x64 (10.0.26200, 12 CPUs), after M8–M10, `sqlite-vec` embedding, and migrations `0001`–`0023`:

| Measure | 2026-12-15 (pre-M8–M12) | 2026-12-16 (current) | Budget | Status |
|---|---|---|---|---|
| Exe size | 112.0 MB (zip 49.9 MB) | 112.9 MB (zip 50.3 MB) | ≤ 130 MB | PASS |
| Cold start | 522 ms | 1750 ms | ≤ 5000 ms | PASS |
| Warm start | 641 ms | 1332 ms | ≤ 2000 ms | PASS |
| Idle working set | 73.4 MB | 77.1 MB | ≤ 150 MB | PASS |
| Idle private bytes | 27.1 MB | 28.4 MB | ≤ 100 MB | PASS |
| Stop | 459 ms | 582 ms | ≤ 5000 ms | PASS |

All six metrics remain well within budget (+0.9 MB exe / +0.4 MB zip and +3.7 MB idle working set since 2026-12-15, reflecting embedded `vec0.dll`, additional modules, and 23 migrations). The optional clean-machine smoke test records first-start timing separately with a fresh Defender scan.
