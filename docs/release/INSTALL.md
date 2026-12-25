# Installing KanbanShift

KanbanShift ships as one portable program for **Windows 10/11 x64** and **macOS 15+** (no .NET, Node.js, or database server required). It listens on `127.0.0.1` and opens in your browser. On first interactive launch with the default data folder, it creates a **KanbanShift** shortcut on your desktop, or an app in `~/Applications` on a Mac. The first start prints the main folder, the program and the desktop icon.

It runs in the background, without a terminal window. **To stop it, right-click its icon next to the clock and choose Stop KanbanShift.** Windows may keep the icon behind the **^** arrow. On a Mac the icon is in the menu bar.

## 1. Requirements

- Windows 10 or 11 (**x64** only), or macOS 15 or newer (Apple silicon or Intel), and a modern browser (Edge, Chrome, or Firefox).
- [Git for Windows](https://git-scm.com/download/win), or on a Mac `xcode-select --install`.
- One installed, signed-in agent CLI: Claude Code, Codex, or Gemini CLI.
- Node.js 18+ only if launching via `npx kanban-shift`.

Run `kanban-shift doctor` to check your system, SQLite + FTS5, `sqlite-vec`, Git, Claude Code, and Codex.

## 2. Install and verify

**Portable ZIP / EXE:** download from [GitHub Releases](https://github.com/Dattrong0512/kanban-shift/releases) and verify against `SHA256SUMS.txt`:

```powershell
Get-FileHash .\kanban-shift-<version>-win-x64.zip -Algorithm SHA256
Get-FileHash .\kanban-shift-<version>-win-x64.exe -Algorithm SHA256
```

Extract to a folder outside OneDrive/Dropbox (for example `%LOCALAPPDATA%\Programs\KanbanShift\`) and run `kanban-shift.exe`. If SmartScreen warns on an unsigned browser download (`ZoneId=3`), choose **More info → Run anyway** (or `Unblock-File .\kanban-shift.exe`) only **after** SHA-256 matches. Signed builds show `Status: Valid` in `Get-AuthenticodeSignature`. Running `kanban-shift.exe` again opens another tab of the same instance; `kanban-shift.exe .` offers to add the current repo.

**macOS:** use `npx`, or download with `curl`, which macOS does not block:

```bash
curl -fL -o kanban-shift https://github.com/Dattrong0512/kanban-shift/releases/download/v<version>/kanban-shift-<version>-osx-arm64
shasum -a 256 kanban-shift
chmod +x kanban-shift && ./kanban-shift
```

Intel Macs use `osx-x64`. The programs are not notarized. After a download with a browser, and only when SHA-256 matches, run `xattr -d com.apple.quarantine kanban-shift` once.

**npm launcher:**

```powershell
npx kanban-shift@latest
cd my-project; npx kanban-shift@latest .
```

**Build from source** (requires .NET SDK 11 and Node.js 22; see [CONTRIBUTING.md](../../CONTRIBUTING.md)):

```powershell
dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish
.\.artifacts\publish\kanban-shift.exe
```

## 3. Commands

| Command | What it does |
|---|---|
| `kanban-shift` | Start in the background (or open a new tab if running) |
| `kanban-shift .` / `<path>` | Start and offer to add that Git repository |
| `kanban-shift --no-browser` | Start in this terminal, show ticket events and errors, open no browser |
| `kanban-shift doctor` | Check prerequisites and print fix hints |
| `kanban-shift status` | Show URL, PID, memory, and data folder |
| `kanban-shift stop` | Stop the server and all child/agent processes |
| `kanban-shift update` | Check GitHub Releases for a newer version |
| `kanban-shift --version` / `--help` | Print version or CLI usage |

## 4. Data locations

| What | Where |
|---|---|
| Database, settings, worktrees | `%LOCALAPPDATA%\KanbanShift\` (override: `KANBANSHIFT_HOME`) |
| Logs (redacted, 14 days kept) | `%LOCALAPPDATA%\KanbanShift\logs\` |
| `sqlite-vec` (`vec0.dll`, SHA-256 verified) | `%LOCALAPPDATA%\KanbanShift\extensions\sqlite-vec-0.1.9\` |
| Bundled `e_sqlite3.dll` (unpacked on first start) | `%TEMP%\.net\kanban-shift\` |
| Playwright CLI and Z3 (installed at the first start when missing) | `%LOCALAPPDATA%\KanbanShift\tools\` |
| Cached `npx` binary | `%LOCALAPPDATA%\KanbanShift\bin\<version>\` |
| Jira and API credentials | Windows Credential Manager (`KanbanShift/...`), or the login keychain on a Mac |

On a Mac the data folder is `~/Library/Application Support/KanbanShift/` with the same content.

## 5. Troubleshooting

- **"could not load its bundled SQLite library (e_sqlite3.dll)":** ensure `%TEMP%` is writable and not quarantined by antivirus, or set `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a writable folder.
- **"Vector search unavailable" / `[FAIL] sqlite-vec`:** verify `%LOCALAPPDATA%\KanbanShift\extensions\` is writable and delete any corrupted `vec0.dll` so it re-extracts. Keyword search (FTS5 + `VietFold`) still works.
- **"could not write to its data folder":** check `%LOCALAPPDATA%\KanbanShift\` permissions or set `KANBANSHIFT_HOME`.
- **"could not open its database":** close other instances; if corrupted, move `data\kanban-shift.db` aside to start fresh.
- Failed starts write redacted details to `logs\startup-error-<time>.log`. Review before sharing publicly.

## 6. Uninstall

1. Run `kanban-shift stop`.
2. Delete the folder holding `kanban-shift.exe`.
3. Optionally delete `%LOCALAPPDATA%\KanbanShift\` and `KanbanShift/...` entries in Windows Credential Manager. On a Mac delete `~/Library/Application Support/KanbanShift/`, `~/Applications/KanbanShift.app` and the `KanbanShift/...` items in Keychain Access.

## Known limits

- Linux and Windows ARM64 are deferred. Unsigned Windows builds trigger SmartScreen; the Mac programs are not notarized.
- Gemini CLI `0.74.0+` supports full `--acp` mode; older builds fall back to read-only Ask sessions.
- Offline keyword search is default; opt-in local semantic search downloads `Model2Vec` (`potion-multilingual-128M`, pinned SHA-256) on demand ([D22](../decisions.md#d22-project-memory-and-optional-local-embeddings)).
