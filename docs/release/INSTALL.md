# Installing KanbanShift

KanbanShift is one portable `kanban-shift.exe` for **Windows 10/11 x64**. It does not need .NET, Node.js or a database
server. It runs a local server on `127.0.0.1` and opens the UI in your browser.

> **Pre-release status:** while 0.1 pre-release builds are being verified, download from GitHub Releases (once a release
> tag is published) or [build from source](../../README.md#build-from-source). The npm (`npx kanban-shift@latest`) and
> WinGet (`Dattrong0512.KanbanShift`) distribution channels become active once published.

## 1. Requirements

- Windows 10 or 11, **x64** only, and a modern browser (Edge, Chrome or Firefox).
- [Git for Windows](https://git-scm.com/download/win).
- At least one agent CLI, installed and signed in: Claude Code or Codex.

`kanban-shift doctor` checks Windows x64, SQLite + FTS5, `sqlite-vec`, Win32 long paths, Git, Claude Code and Codex, and
prints a fix hint for anything missing.

## 2. Verify the download

Each GitHub Release lists the SHA-256 of the `.exe` and the `.zip` in `SHA256SUMS.txt`. In PowerShell:

```powershell
Get-FileHash .\kanban-shift-<version>-win-x64.zip -Algorithm SHA256
# or for the standalone executable:
Get-FileHash .\kanban-shift-<version>-win-x64.exe -Algorithm SHA256
```

The hash must match the line for that file in `SHA256SUMS.txt`. If it does not, delete the file and download it again.

## 3. First start

1. Extract the zip to a folder you own, for example `%LOCALAPPDATA%\Programs\KanbanShift\`. Avoid folders synced by
   OneDrive or Dropbox.
2. Run `kanban-shift.exe` (double-click, or `.\kanban-shift.exe` in a terminal).
3. **SmartScreen / Mark-of-the-Web:** pre-release builds are not code-signed by default, so Windows may show
   *"Windows protected your PC"* for a file downloaded through a browser (`ZoneId=3`). Choose **More info → Run anyway**
   only **after** the SHA-256 checksum matches `SHA256SUMS.txt`. Alternatively, run `Unblock-File .\kanban-shift.exe`
   once. *(If a release is code-signed, `Get-AuthenticodeSignature .\kanban-shift.exe` reports `Status: Valid`.)*
4. The browser opens `http://127.0.0.1:<port>/` and signs you in automatically with a one-time token. Running
   `kanban-shift.exe` again opens another tab of the same instance.

To open a repository directly, run it from inside the repository: `kanban-shift.exe .`

Once published to npm or WinGet, you can also run:

```powershell
# npm launcher (requires Node.js 18+; downloads and verifies the release exe automatically)
npx kanban-shift@latest
cd my-project; npx kanban-shift@latest .

# WinGet portable package
winget install Dattrong0512.KanbanShift
```

## 4. Commands

| Command | What it does |
|---|---|
| `kanban-shift` | Start (or open a new tab if already running) |
| `kanban-shift .` / `kanban-shift <path>` | Start and offer to add that Git repository |
| `kanban-shift --no-browser` | Start without opening a browser |
| `kanban-shift doctor` | Check Windows x64, SQLite + FTS5, `sqlite-vec`, long paths, Git, Claude Code and Codex |
| `kanban-shift status` | Show URL, PID, memory and data folder of the running instance |
| `kanban-shift stop` | Stop the running instance and every agent/child process it started |
| `kanban-shift update` | Check GitHub Releases for a newer version and show how to update |
| `kanban-shift --version` | Print the version |
| `kanban-shift --help` | Show CLI usage |

## 5. Where things are

| What | Where |
|---|---|
| Database, settings, worktrees | `%LOCALAPPDATA%\KanbanShift\` (override with `KANBANSHIFT_HOME`) |
| Logs (secrets redacted, 14 days kept) | `%LOCALAPPDATA%\KanbanShift\logs\` |
| Native `sqlite-vec` extension (`vec0.dll`, SHA-256 verified) | `%LOCALAPPDATA%\KanbanShift\extensions\sqlite-vec-0.1.9\` |
| Native SQLite library (`e_sqlite3.dll`), unpacked on first start | `%TEMP%\.net\kanban-shift\` |
| Cached binary downloaded by `npx kanban-shift` | `%LOCALAPPDATA%\KanbanShift\bin\<version>\` |
| Jira and API credentials | Windows Credential Manager (`KanbanShift/...`) |

## 6. Troubleshooting

- **"could not load its bundled SQLite library (e_sqlite3.dll)"**: the library is unpacked to `%TEMP%\.net\` on first
  start. Check that `%TEMP%` is writable and that antivirus did not quarantine the file, then start again. To unpack it
  somewhere else, set `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a writable folder before starting.
- **"Vector search unavailable" / `[FAIL] sqlite-vec` in `doctor`**: check that `%LOCALAPPDATA%\KanbanShift\extensions\`
  is writable and delete any corrupted `vec0.dll` so KanbanShift can re-extract and verify it. Keyword search (FTS5 +
  `VietFold`) remains available.
- **"could not write to its data folder"**: check that `%LOCALAPPDATA%\KanbanShift\` is writable, or set
  `KANBANSHIFT_HOME`.
- **"could not open its database"**: close other copies of KanbanShift. If the file is damaged, move
  `data\kanban-shift.db` aside to start fresh.
- Every failed start writes redacted details to `logs\startup-error-<time>.log`. Review it for anything private before
  attaching it to an issue report.

## 7. Uninstall

1. `kanban-shift stop`
2. Delete the folder that holds `kanban-shift.exe` (or run `winget uninstall Dattrong0512.KanbanShift` if installed via
   WinGet).
3. Optional: delete `%LOCALAPPDATA%\KanbanShift\` (all projects, tickets, history, cached `npx` binaries and extracted
   extensions) and the `KanbanShift/...` entries in Windows Credential Manager.

## Known limits

- Pre-release builds are not code-signed by default (see step 3 for SmartScreen verification guidance).
- Windows x64 only (Linux, macOS and ARM64 are deferred).
- Gemini CLI and OpenCode are detection-only (blocked for ticket sessions pending permission and isolation verification).
- Local semantic search (`Model2Vec` opt-in download) is available; larger multilingual retrieval benchmarks remain open
  ([docs/poc/memory.md](../poc/memory.md)).
