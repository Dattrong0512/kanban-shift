# Clean-machine smoke test (D31)

Required before every release from 0.1 on. It proves that the exe from the GitHub Release runs on a Windows x64 machine
that has **no .NET and no Node.js**, and that SmartScreen, Defender and native-library failures behave as documented.

## Machine

Use a machine that never had a .NET SDK/runtime or Node.js installed:

- a fresh VM (Hyper-V "Quick Create" Windows 11 dev environment, VirtualBox or VMware with a Windows 11 evaluation image),
- or Windows Sandbox (Windows Pro/Enterprise only),
- or a spare PC after a Windows reset.

Defender must be on with default settings. Install only Git for Windows (and an agent CLI, for step 4).

## 1. Automated checks

1. In the VM, open the GitHub Release page **in a browser** and download `kanban-shift-<v>-win-x64.exe`,
   `kanban-shift-<v>-win-x64.zip` and `SHA256SUMS.txt`. Downloading through a browser adds Mark-of-the-Web, which is
   what SmartScreen checks.
2. Download `tools/release/smoke-test.ps1` from the same tag.
3. In Windows PowerShell (5.1 is fine) or PowerShell 7:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\smoke-test.ps1 -Exe .\kanban-shift-<v>-win-x64.exe -Sums .\SHA256SUMS.txt -Report .\smoke-results.md
   ```

The script uses its own data folders and instance names and checks:

| Check | Expected |
|---|---|
| No .NET / Node.js on PATH | neither found |
| SHA-256 | matches `SHA256SUMS.txt` |
| Mark-of-the-Web, signature | recorded (`ZoneId=3`, `NotSigned` for 0.1) |
| `--version`, `doctor` | version printed; SQLite loaded with FTS5 |
| Native unpack | `e_sqlite3.dll` unpacked to the extraction folder |
| Start, dashboard, API, stop | listening on `127.0.0.1`, dashboard with CSP, `401` without a session, clean stop |
| Extraction folder not writable | exits non-zero with the .NET host's "Failure processing application bundle" message |
| Unpacked `e_sqlite3.dll` deleted | the host unpacks it again and the app starts |
| Unpacked `e_sqlite3.dll` locked or corrupted | exit 1, "could not load its bundled SQLite library", details in `logs\startup-error-*.log` |
| Data folder not writable | exit 1, "could not write to its data folder" |
| `vec0.dll` hash mismatch | doctor verifies and loads sqlite-vec, then rejects a corrupted copy in the temporary smoke folder |
| Defender detections | none for the exe or the unpacked DLLs |

No case may hang, crash with "Unhandled exception" or exit 0 after a failure.

## 2. Manual checks

| # | Step | Expected |
|---|---|---|
| M1 | Double-click the downloaded exe | SmartScreen "Windows protected your PC" (unsigned). **More info → Run anyway** starts it. Record what was shown. |
| M2 | Extract the zip with Explorer and run the exe inside | Same SmartScreen behaviour (Mark-of-the-Web carries over from the zip) |
| M3 | First start | Browser opens `http://127.0.0.1:<port>/` and signs in without a prompt; onboarding shows Windows, SQLite and Git as ok |
| M4 | Run the exe a second time | A new tab of the same instance opens; no second server |
| M5 | Add a Git repository, import or create a ticket, start it with an installed agent CLI | Ticket moves through Explain and Plan |
| M6 | End `kanban-shift.exe` in Task Manager while an agent runs | No agent or child process is left (Job Object, D9); next start marks the step Interrupted |
| M7 | Defender: right-click the exe and `%TEMP%\.net\kanban-shift\` → *Scan with Microsoft Defender* | No threats |
| M8 | `kanban-shift stop` | Server and agents exit |

## 3. Results

Paste `smoke-results.md` and the manual results here (or in the release notes) for each release.

### 0.1.0-rc.1 — developer machine pre-run (not a clean machine)

Run on the developer machine on 2026-12-15 to validate the script and the failure messages. It does **not** satisfy the
clean-machine requirement: .NET and Node.js are installed, and the exe was built locally, so it has no Mark-of-the-Web.

| Check | Outcome | Detail |
|---|---|---|
| No .NET / Node.js on PATH | FAIL (expected here) | developer machine |
| SHA-256 matches SHA256SUMS.txt | PASS | |
| Mark-of-the-Web, signature | INFO | none (local build); NotSigned |
| `--version`, `doctor` SQLite + FTS5 | PASS | SQLite 3.53.4 |
| e_sqlite3.dll unpacked | PASS | |
| Start, dashboard, API 401, stop | PASS | cold start 1.5 s, 79 MB working set |
| Extraction folder not writable | PASS | .NET host: "Failure processing application bundle." |
| Unpacked e_sqlite3.dll deleted | PASS (recovered) | unpacked again, started |
| Unpacked e_sqlite3.dll locked | PASS | exit 1, clear message |
| Unpacked e_sqlite3.dll corrupted | PASS | exit 1, clear message |
| Data folder not writable | PASS | exit 1, clear message |
| Defender detections | PASS | none |

The pre-run found and fixed two bugs: failed starts exited with code 0 (the app Job Object killed the process before
`Main` returned), and a corrupted or locked `e_sqlite3.dll` crashed with an unhandled exception after the message,
because disposing the database touched SQLite again.

### 0.1.0 — clean machine

Pending: not run yet.
