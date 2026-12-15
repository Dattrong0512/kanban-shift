# Installing KanbanShift (Release 0.1, pre-release)

KanbanShift is one portable `kanban-shift.exe` for **Windows 10/11 x64**. It does not need .NET, Node.js or a database
server. It runs a local server on `127.0.0.1` and opens the UI in your browser.

## 1. Requirements

- Windows 10 or 11, x64, and a modern browser (Edge, Chrome or Firefox).
- [Git for Windows](https://git-scm.com/download/win).
- At least one agent CLI, installed and signed in: Claude Code or Codex.

`kanban-shift doctor` checks all of these and prints a fix for anything missing.

## 2. Verify the download

Each release lists the SHA-256 of the `.exe` and the `.zip` in `SHA256SUMS.txt`. In PowerShell:

```powershell
Get-FileHash .\kanban-shift-0.1.0-win-x64.zip -Algorithm SHA256
```

The hash must match the line for that file. If it does not, delete the file and download it again.

## 3. First start

1. Extract the zip to a folder you own, for example `%LOCALAPPDATA%\Programs\KanbanShift\`. Avoid folders synced by
   OneDrive.
2. Run `kanban-shift.exe` (double-click, or `.\kanban-shift.exe` in a terminal).
3. **SmartScreen:** builds are not code-signed yet, so Windows may show *"Windows protected your PC"*. Choose
   **More info → Run anyway**, but only after the checksum matched. Alternatively, run
   `Unblock-File .\kanban-shift.exe` once.
4. The browser opens `http://127.0.0.1:<port>/` and signs you in automatically with a one-time token. Running
   `kanban-shift.exe` again opens another tab of the same instance.

To open a repository directly, run it from inside the repository: `kanban-shift.exe .`

## 4. Commands

| Command | What it does |
|---|---|
| `kanban-shift` | Start (or open a new tab if already running) |
| `kanban-shift .` | Start and offer to add the Git repository you are in |
| `kanban-shift --no-browser` | Start without opening a browser |
| `kanban-shift doctor` | Check Windows, SQLite, Git and the agent CLIs |
| `kanban-shift status` | Show URL, PID and memory of the running instance |
| `kanban-shift stop` | Stop the running instance and every agent it started |
| `kanban-shift update` | Check GitHub Releases for a newer version and show how to update |
| `kanban-shift --version` | Print the version |

## 5. Where things are

| What | Where |
|---|---|
| Database, settings, worktrees | `%LOCALAPPDATA%\KanbanShift\` (override with `KANBANSHIFT_HOME`) |
| Logs (secrets redacted, 14 days kept) | `%LOCALAPPDATA%\KanbanShift\logs\` |
| Native SQLite library, unpacked on first start | `%TEMP%\.net\kanban-shift\` |
| Jira and API credentials | Windows Credential Manager (`KanbanShift/...`) |

## 6. Troubleshooting

- **"could not load its bundled SQLite library (e_sqlite3.dll)"**: the library is unpacked to `%TEMP%\.net\` on first
  start. Check that `%TEMP%` is writable and that antivirus did not quarantine the file, then start again. To unpack it
  somewhere else, set `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a writable folder before starting.
- **"could not write to its data folder"**: check that `%LOCALAPPDATA%\KanbanShift\` is writable, or set
  `KANBANSHIFT_HOME`.
- **"could not open its database"**: close other copies of KanbanShift. If the file is damaged, move
  `data\kanban-shift.db` aside to start fresh.
- Every failed start writes the details to `logs\startup-error-<time>.log`. Attach that file when you report a problem,
  after checking it for anything private.

## 7. Uninstall

1. `kanban-shift stop`
2. Delete the folder that holds `kanban-shift.exe`.
3. Optional: delete `%LOCALAPPDATA%\KanbanShift\` (all projects, tickets and history) and the `KanbanShift/...` entries in
   Credential Manager.

## Known limits of 0.1

- The exe is not code-signed (see step 3).
- Windows x64 only.
- Memory search, the Ticket Watcher, hooks and skills come in later releases.
