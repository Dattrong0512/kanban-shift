# Clean-machine smoke test (D31, optional)

Optional verification guide (no longer a release gate). When you want to verify a release on a Windows x64 machine that
has **no .NET and no Node.js**, use this guide to prove that the exe from the GitHub Release starts cleanly and that
SmartScreen, Defender and native-library failures behave as documented.

## Machine

Use a machine that never had a .NET SDK/runtime or Node.js installed:

- a fresh VM (see the free setup options below),
- Windows Sandbox (Windows Pro/Enterprise only),
- or a spare PC after a Windows reset.

Defender must be on with default settings. Install only Git for Windows (and an agent CLI, for manual step M5).

### Setting up a free clean Windows x64 VM

Windows 11 Home does **not** include Windows Sandbox or Hyper-V. Use one of these free setups if you want to run the optional D31 smoke test cleanly:

#### Option A — Windows 11 Home (free): VirtualBox or VMware Workstation Pro + Microsoft Evaluation ISO

1. Download the official 90-day free **Windows 11 Enterprise Evaluation (x64 ISO)** from the Microsoft Evaluation Center:
   `https://www.microsoft.com/en-us/evalcenter/evaluate-windows-11-enterprise`
   *(Note: avoid the "Windows 11 Development Environment" VM image for the no-.NET/no-Node check, because it pre-installs Visual Studio and developer toolchains.)*
2. Install a free hypervisor:
   - [Oracle VirtualBox](https://www.virtualbox.org/) 7.x (open-source GPLv3 hypervisor), or
   - [VMware Workstation Pro](https://www.vmware.com/products/desktop-hypervisor/workstation-and-fusion) (free for personal use).
3. Create a new Windows 11 x64 VM with at least **4 GB RAM**, **2 vCPUs**, **40 GB disk**, **UEFI**, and **TPM 2.0** enabled. Attach the evaluation ISO and install Windows 11.
4. Finish setup with a local account, leave **Microsoft Defender** enabled at default settings, and do **not** install .NET or Node.js.
5. Verify the VM is clean in PowerShell:
   ```powershell
   Get-Command dotnet -ErrorAction SilentlyContinue   # must return nothing
   Get-Command node -ErrorAction SilentlyContinue     # must return nothing
   ```
6. Take a VM **snapshot** named `clean-base` so you can revert in seconds before testing every release candidate or final release. (Optionally take a second snapshot `clean-with-git` after installing Git for Windows for manual step M5.)

#### Option B — Windows 10/11 Pro or Enterprise (built-in, free)

- **Hyper-V:** enable Hyper-V from an elevated PowerShell prompt (`Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -All`), reboot, create a Generation 2 VM from the Windows 11 Enterprise Evaluation ISO above, verify `dotnet` and `node` are absent, and create a Hyper-V Checkpoint.
- **Windows Sandbox:** enable it with `Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -All` and reboot. Launch **Windows Sandbox** from Start; it boots a clean disposable Windows x64 desktop with no .NET or Node.js. *(Note: Sandbox discards state on close and may not run full Defender real-time scans; use a persistent Hyper-V/VirtualBox VM when verifying Defender detections and reboot persistence.)*

## 1. Automated checks

1. In the VM, open the GitHub Release page **in a browser** and download `kanban-shift-<v>-win-x64.exe`,
   `kanban-shift-<v>-win-x64.zip` and `SHA256SUMS.txt`. Downloading through a browser adds Mark-of-the-Web, which is
   what SmartScreen checks.
2. Download `tools/release/smoke-test.ps1` from the same tag.
3. In Windows PowerShell 5.1 (built into Windows) or PowerShell 7:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\smoke-test.ps1 -Exe .\kanban-shift-<v>-win-x64.exe -Sums .\SHA256SUMS.txt -Report .\smoke-results.md
   ```

The script uses its own data folders and instance names and checks:

| Check | Expected |
|---|---|
| No .NET / Node.js on PATH | neither found |
| SHA-256 | matches `SHA256SUMS.txt` |
| Mark-of-the-Web, signature | recorded (`ZoneId=3`; `NotSigned` for unsigned 0.1 or `Valid` when signed) |
| `--version`, `doctor` | version printed; SQLite loaded with FTS5 |
| Native unpack | `e_sqlite3.dll` unpacked to the extraction folder |
| Start, dashboard, API, stop | listening on `127.0.0.1`, dashboard with CSP, `401` without a session, clean stop |
| Extraction folder not writable | exits non-zero with the .NET host's "Failure processing application bundle" message |
| Unpacked `e_sqlite3.dll` deleted | the host unpacks it again and the app starts |
| Unpacked `e_sqlite3.dll` locked or corrupted | exit 1, "could not load its bundled SQLite library", details in `logs\startup-error-*.log` |
| Data folder not writable | exit 1, "could not write to its data folder" |
| `vec0.dll` load & hash mismatch | `doctor` verifies and loads `sqlite-vec`, then rejects a corrupted copy in the temporary smoke folder |
| Defender detections | none for the exe or the unpacked DLLs (`e_sqlite3.dll`, `vec0.dll`) |

No case may hang, crash with "Unhandled exception" or exit 0 after a failure.

## 2. Manual checks

| # | Step | Expected |
|---|---|---|
| M1 | Double-click the downloaded exe | Unsigned: SmartScreen shows "Windows protected your PC" and **More info → Run anyway** starts it. Signed: runs without the unknown-publisher block. Record what was shown. |
| M2 | Extract the zip with Explorer and run the exe inside | Same SmartScreen behaviour (Mark-of-the-Web carries over from the zip) |
| M3 | First start | Browser opens `http://127.0.0.1:<port>/` and signs in without a prompt; onboarding shows Windows, SQLite and Git as ok |
| M4 | Run the exe a second time | A new tab of the same instance opens; no second server |
| M5 | Add a Git repository, import or create a ticket, start it with an installed agent CLI | Ticket moves through Explain and Plan |
| M6 | End `kanban-shift.exe` in Task Manager while an agent runs | No agent or child process is left (Job Object, D9); next start marks the step Interrupted |
| M7 | Defender: right-click the exe and `%TEMP%\.net\kanban-shift\` → *Scan with Microsoft Defender* | No threats |
| M8 | `kanban-shift stop` | Server and agents exit |

## 3. Results

Paste `smoke-results.md` and the manual results here (or in the release notes) for each release.

### 0.1.0-rc.1 — developer machine pre-run (2026-12-16, NOT a clean machine)

Run on the developer machine (Windows 11 Home Single Language 10.0.26200 x64) on 2026-12-16 in **both Windows PowerShell 5.1 and PowerShell 7** against a locally packaged `kanban-shift-0.1.0-rc.1-win-x64.exe` (SHA-256 `64c3b55fc8ec3e9a5a2bc7c2d2201e1444ca8d31b16eadb95588acbb3ccad658`). This validates the script and runtime error handling, and is explicitly **not** a clean-machine run: `.NET 11.0.101` and `Node.js v22.23.4` are installed on this host, and the local build has no Mark-of-the-Web.

| Check | Outcome | Detail |
|---|---|---|
| Machine | INFO | Microsoft Windows 11 Home Single Language 10.0.26200 64-bit |
| No .NET on PATH | FAIL (expected on dev host) | `dotnet.exe` installed on dev machine |
| No Node.js on PATH | FAIL (expected on dev host) | `node.exe` installed on dev machine |
| SHA-256 matches SHA256SUMS.txt | PASS | Matched `dist/SHA256SUMS.txt` |
| Mark-of-the-Web on exe | INFO | none (local build) |
| Authenticode signature | INFO | `NotSigned` (unsigned is expected for 0.1) |
| `--version` | PASS | `0.1.0-rc.1` in ~113 ms |
| `doctor`: SQLite + FTS5 | PASS | `[ok] SQLite Loaded, FTS5 available (3.53.4)` |
| `e_sqlite3.dll` unpacked | PASS | unpacked under temp extraction dir |
| Start (first, cold) | PASS | listening on `127.0.0.1:7420` in ~1.5 s |
| Dashboard served | PASS | HTTP 200, CSP header `True` |
| API refuses unauthenticated calls | PASS | HTTP 401 |
| Memory after start | INFO | ~82–83 MB working set |
| Stop | PASS | exit 0 |
| Extraction folder not writable | PASS | exit `-2147450720`: "Failure processing application bundle." |
| Unpacked `e_sqlite3.dll` deleted | INFO (recovered) | unpacked again, started cleanly |
| Unpacked `e_sqlite3.dll` locked | PASS | exit 1, clear SQLite load error message |
| Unpacked `e_sqlite3.dll` corrupted | PASS | exit 1, clear SQLite load error message |
| Data folder not writable | PASS | exit 1, clear data folder permission message |
| `doctor` loads `sqlite-vec` | PASS | Extract and query `vec_version()` |
| `sqlite-vec` (`vec0.dll`) hash mismatch | PASS | `doctor` rejected modified DLL (`[FAIL] sqlite-vec`) |
| Defender detections | PASS | none for the exe or unpacked DLLs |

Bugs found and fixed during the 2026-12-16 dev pre-run:

- `tools/release/smoke-test.ps1` crashed on Windows PowerShell 5.1 (the built-in shell on a clean Windows VM) because `ProcessStartInfo.ArgumentList` and `Process.Kill(bool)` are .NET Core-only APIs; switched to quoted `Arguments` and a PowerShell 5.1/7-compatible `Stop-ProcessTree` helper.
- `Invoke-Exe -UntilListening` could block past `$TimeoutSeconds` on `StandardOutput.ReadLine()`; switched to bounded `ReadLineAsync().Wait(...)` and added `vec0` to the Defender detection filter.

*(Earlier 2026-12-15 dev pre-run also found and fixed exit code 0 on failed starts and an unhandled exception during dispose when `e_sqlite3.dll` was corrupted or locked.)*

### Clean Windows x64 VM (optional)

Optional and not required to publish a release; run against assets downloaded from GitHub Releases and record results here whenever desired.
