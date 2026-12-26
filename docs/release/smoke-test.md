# Clean-machine smoke test (D31, optional)

Optional, not a release gate. Use this guide to confirm that KanbanShift Desktop from a GitHub Release starts cleanly on Windows x64 with **no .NET and no Node.js** installed, and that SmartScreen, Defender, and native-library errors behave as documented.

## Machine setup

Use a fresh VM, Windows Sandbox (Pro/Enterprise), or reset PC with Defender on at default settings. Install only Git for Windows (and an agent CLI for M5).

- **Free VM (Windows 11 Home):** download the 90-day [Windows 11 Enterprise Evaluation x64 ISO](https://www.microsoft.com/en-us/evalcenter/evaluate-windows-11-enterprise) (avoid the pre-installed dev image), install [VirtualBox](https://www.virtualbox.org/) 7.x or [VMware Workstation Pro](https://www.vmware.com/products/desktop-hypervisor/workstation-and-fusion), allocate ≥4 GB RAM, 2 vCPUs, 40 GB disk, UEFI, and TPM 2.0, and snapshot as `clean-base` after confirming:
  ```powershell
  Get-Command dotnet -ErrorAction SilentlyContinue   # must return nothing
  Get-Command node -ErrorAction SilentlyContinue     # must return nothing
  ```
- **Pro/Enterprise:** use Hyper-V (`Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -All`) or Windows Sandbox (`Containers-DisposableClientVM`). Sandbox discards state on close and may skip full Defender scans.

## 1. Automated checks

Download `kanban-shift-desktop-<v>-win-x64.exe` and `SHA256SUMS.txt` **in a browser** (adds Mark-of-the-Web), plus `tools/release/smoke-test.ps1` from the same tag. Install KanbanShift, choose **Stop KanbanShift** in the menu of its icon, then run in PowerShell 5.1 or 7:

```powershell
powershell -ExecutionPolicy Bypass -File .\smoke-test.ps1 -Installer .\kanban-shift-desktop-<v>-win-x64.exe -Sums .\SHA256SUMS.txt -Report .\smoke-results.md
```

It tests the backend of the installed app. `-Exe` names another one.

| Check | Expected |
|---|---|
| No .NET / Node.js on `PATH` | Neither found |
| SHA-256 | Matches `SHA256SUMS.txt` |
| Mark-of-the-Web, signature | Recorded (`ZoneId=3`; `NotSigned` or `Valid`) |
| `--version`, `doctor` | Version printed; SQLite + FTS5 loaded |
| Native unpack | `e_sqlite3.dll` unpacked to extraction folder |
| Start, dashboard, API, stop | `127.0.0.1`, CSP header, `401` unauthenticated, clean stop |
| Extraction folder read-only | Non-zero exit with bundle extraction error |
| Deleted `e_sqlite3.dll` | Re-unpacked and starts |
| Locked/corrupted `e_sqlite3.dll` | Exit 1, SQLite load error + `logs\startup-error-*.log` |
| Data folder read-only | Exit 1, data-folder permission error |
| `vec0.dll` load & hash mismatch | `doctor` loads `sqlite-vec` and rejects corrupted copy |
| Defender detections | None for exe, `e_sqlite3.dll`, or `vec0.dll` |

No case may hang, crash with an unhandled exception, or exit 0 on failure.

## 2. Manual checks

| # | Step | Expected |
|---|---|---|
| M1 | Double-click the downloaded installer | Unsigned: SmartScreen → **More info → Run anyway** starts it; signed: runs directly. No question for administrator rights |
| M2 | First start | The window opens and is signed in; Windows, SQLite and Git ok |
| M3 | Close the window, then start KanbanShift again | The icon next to the clock stayed; the same page opens |
| M4 | Uninstall, install again | Tickets are still there |
| M5 | Add repo, import ticket, start with CLI | Moves through Explain and Plan |
| M6 | Kill `kanban-shift.exe` during a run | No orphan child processes (Job Object, D9); step marked Interrupted |
| M7 | Defender scan exe & `%TEMP%\.net\kanban-shift\` | No threats |
| M8 | **Stop KanbanShift**, **Stop all** | Backend, terminal daemon and agents exit |

## 3. Results

### 0.1.0-rc.1 — developer machine pre-run (2026-12-16, NOT a clean machine)

Run on Windows 11 Home x64 (10.0.26200) in PowerShell 5.1 and 7 against local `kanban-shift-0.1.0-rc.1-win-x64.exe` (SHA-256 `64c3b55fc8ec3e9a5a2bc7c2d2201e1444ca8d31b16eadb95588acbb3ccad658`). `.NET 11.0.101` and `Node.js v22.23.4` were installed and there was no Mark-of-the-Web.

- **Passed:** SHA-256 match, `--version` (~113 ms), `doctor` SQLite + FTS5 (`3.53.4`) and `sqlite-vec`, `e_sqlite3.dll` unpack/re-unpack, cold start (`127.0.0.1:7420`, ~1.5 s), CSP header, `401` unauthenticated, clean stop (~82–83 MB working set), non-writable extraction/data folders, locked/corrupted `e_sqlite3.dll`, corrupted `vec0.dll` rejection, and zero Defender detections.
- **Expected dev-host failures:** `No .NET on PATH` and `No Node.js on PATH`.
- **Fixes from pre-run:** replaced .NET Core-only `ArgumentList`/`Kill(bool)` in `tools/release/smoke-test.ps1` for PowerShell 5.1 compatibility, bounded `ReadLineAsync().Wait(...)` timeouts, and added `vec0` to Defender detection checks. Earlier 2026-12-15 pre-run fixed exit code 0 on failed starts and dispose crashes with bad `e_sqlite3.dll`.

### Clean Windows x64 VM (optional)

Record results here after running against downloaded GitHub Release assets whenever desired.
