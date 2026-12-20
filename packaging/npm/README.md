# kanban-shift

Launcher for [KanbanShift](https://github.com/Dattrong0512/kanban-shift) — a local-first agentic Kanban workspace for Windows x64.

```powershell
npx kanban-shift@latest                    # open the dashboard
cd my-project; npx kanban-shift@latest .   # open it and offer to add this Git repository
npx kanban-shift@latest doctor             # check Windows, SQLite, Git and the agent CLIs
```

## How it works

On first run for a published version, the launcher downloads `kanban-shift.exe` from GitHub Releases into `%LOCALAPPDATA%\KanbanShift\bin\<version>\`, verifies its SHA-256 digest against the `checksums.json` shipped inside this npm package, and starts the local server on `127.0.0.1`.

The executable creates a **KanbanShift** shortcut on your desktop on first interactive launch. Launch a newer npm version to update the shortcut target.

Pre-release reservation builds without a bundled release checksum exit with instructions to wait for or install a published GitHub Release.

## Requirements

- Windows 10/11 **x64** only for now (other operating systems and CPU architectures are rejected with an error). Linux and macOS support is planned for a later release.
- Node.js 18+ (only for this launcher; the downloaded `kanban-shift.exe` needs neither .NET nor Node.js)
- Git for Windows and one locally installed agent CLI: Claude Code, Codex or Gemini CLI

Licensed under [Apache-2.0](https://github.com/Dattrong0512/kanban-shift/blob/main/LICENSE).
