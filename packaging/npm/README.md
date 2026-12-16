# kanban-shift

Launcher for [KanbanShift](https://github.com/Dattrong0512/kanban-shift) — a local-first agentic Kanban workspace for Windows x64.

```powershell
npx kanban-shift@latest                    # open the dashboard
cd my-project; npx kanban-shift@latest .   # open it and offer to add this Git repository
npx kanban-shift@latest doctor             # check Windows, SQLite, Git, Claude Code, Codex
```

## How it works

On first run for a published version, the launcher downloads `kanban-shift.exe` from GitHub Releases into `%LOCALAPPDATA%\KanbanShift\bin\<version>\`, verifies its SHA-256 digest against the `checksums.json` shipped inside this npm package, and starts the local server on `127.0.0.1`.

Pre-release reservation builds without a bundled release checksum exit with instructions to wait for or install a published GitHub Release.

## Requirements

- Windows 10/11 **x64** only (other operating systems and CPU architectures are rejected with an error)
- Node.js 18+ (only for this launcher; the downloaded `kanban-shift.exe` needs neither .NET nor Node.js)
- Git for Windows and at least one locally installed and signed-in agent CLI (Claude Code or Codex)

Licensed under [Apache-2.0](https://github.com/Dattrong0512/kanban-shift/blob/main/LICENSE).
