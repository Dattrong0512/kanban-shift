# kanban-shift

Launcher for [KanbanShift](https://github.com/Dattrong0512/kanban-shift) — a local-first agentic Kanban workspace for Windows x64 and macOS.

```powershell
npx kanban-shift@latest                    # open the dashboard
cd my-project; npx kanban-shift@latest .   # open it and offer to add this Git repository
npx kanban-shift@latest doctor             # check this computer, SQLite, Git and the agent CLIs
```

## How it works

On first run for a published version, the launcher downloads the program for your computer from GitHub Releases into `%LOCALAPPDATA%\KanbanShift\bin\<version>\` (`~/Library/Application Support/KanbanShift/bin/<version>/` on a Mac), verifies its SHA-256 digest against the bundled `checksums.json`, and starts the local server on `127.0.0.1`. On first interactive launch it creates a **KanbanShift** desktop shortcut (an app in `~/Applications` on a Mac); stop KanbanShift before running a newer npm version to refresh it.

Reservation builds without a bundled checksum exit with instructions to wait for or install a published GitHub Release.

## Requirements

- Windows 10/11 **x64**, or macOS 15+ on Apple silicon or Intel
- Node.js 18+ (launcher only; the program needs neither .NET nor Node.js)
- Git and one installed agent CLI: Claude Code, Codex, or Gemini CLI

Licensed under [Apache-2.0](https://github.com/Dattrong0512/kanban-shift/blob/main/LICENSE).
