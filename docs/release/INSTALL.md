# Install KanbanShift

## 1. Requirements

- Windows 10 or 11 (x64), or macOS 15 or newer (Apple silicon or Intel).
- [Git for Windows](https://git-scm.com/download/win), or on a Mac `xcode-select --install`. Creating a worktree before the repository's first commit requires Git 2.42 or later.
- One installed, signed-in agent CLI: Claude Code, Codex, Antigravity CLI or Gemini CLI.

Everything else is in the installer, also the Playwright CLI and the Z3 solver. You need no .NET, Node.js or database.

## 2. Install

Download from [GitHub Releases](https://github.com/Dattrong0512/kanban-shift/releases/latest):

| System | File |
|---|---|
| Windows x64 | `kanban-shift-desktop-<version>-win-x64.exe` |
| Mac, Apple silicon | `kanban-shift-desktop-<version>-mac-arm64.dmg` |
| Mac, Intel | `kanban-shift-desktop-<version>-mac-x64.dmg` |

Compare the SHA-256 with `SHA256SUMS.txt` of the same release:

```powershell
Get-FileHash .\kanban-shift-desktop-<version>-win-x64.exe -Algorithm SHA256
```

```bash
shasum -a 256 kanban-shift-desktop-<version>-mac-arm64.dmg
```

The installers are not signed yet. Only when the SHA-256 matches:
- **Windows:** SmartScreen shows a warning. Choose **More info → Run anyway**. The installer needs no administrator rights.
- **macOS:** drag KanbanShift into Applications and open it. macOS blocks it the first time. Open **System Settings → Privacy & Security** and choose **Open Anyway**.

**You used `npx kanban-shift` or the portable program?** Stop it with its icon next to the clock, then install KanbanShift Desktop. It uses the same data folder, so your tickets are there. You can delete the old program, its desktop shortcut and `%LOCALAPPDATA%\KanbanShift\bin`.

## 3. Close, stop and update

- **Closing the window stops nothing.** Workflows and terminal agents go on. The icon next to the clock (in the menu bar on a Mac) opens the window again, or a browser with the same page.
- **To stop everything,** right-click that icon and choose **Stop KanbanShift**. When terminal agents run, it asks whether they go on.
- **Settings → Updates:** **Check** tells you about a new version, **Install** also loads it and installs it when you quit, **Off** looks only when you ask. **Update & Restart** waits until nothing is interrupted. On a Mac without a signed app you download the new version yourself.

## 4. Where things are

| What | Windows | macOS |
|---|---|---|
| Tickets, settings, logs (redacted, 14 days), and the browser for QA on a computer without Edge and Chrome | `%LOCALAPPDATA%\KanbanShift\` | `~/Library/Application Support/KanbanShift/` |
| Programs of the running version, window settings | `%LOCALAPPDATA%\KanbanShift Desktop\` | `~/Library/Application Support/KanbanShift Desktop/` |
| Jira and API credentials | Credential Manager (`KanbanShift/...`) | Login keychain (`KanbanShift/...`) |

`KANBANSHIFT_HOME` moves the first folder.

## 5. When something is wrong

- The setup page checks SQLite, search, Git and the agent CLIs and shows how to fix each one. **Settings → Diagnostics** shows failed events.
- **"could not load its bundled SQLite library":** `%TEMP%` must be writable, and the antivirus must not hold `e_sqlite3.dll`. `DOTNET_BUNDLE_EXTRACT_BASE_DIR` sets another folder.
- **"could not write to its data folder":** check the rights of the data folder.
- **"could not open its database":** if the file is damaged, move `data\kanban-shift.db` away to start fresh.
- A failed start writes `logs\startup-error-<time>.log` with secrets removed. Read it before you share it.

## 6. Uninstall

1. Choose **Stop KanbanShift** in the menu of its icon, and stop the terminal agents too.
2. Windows: **Settings → Apps → KanbanShift → Uninstall**. macOS: move KanbanShift from Applications to the Trash.
3. Your tickets stay. To remove them too, delete the folders above and the `KanbanShift/...` credentials.

## Build it yourself

You need the tools of [CONTRIBUTING.md](../../CONTRIBUTING.md) and PowerShell 7. The installer is in `.artifacts/dist` afterwards.

```powershell
pwsh tools/release/package.ps1 -Version 0.0.1
```
