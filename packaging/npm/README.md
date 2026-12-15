# kanban-shift (npm launcher)

Runs [KanbanShift](https://github.com/Dattrong0512/kanban-shift) — a local-first agentic Kanban for Windows — without
cloning or installing .NET:

```powershell
npx kanban-shift@latest            # open the dashboard
cd my-project; npx kanban-shift@latest .   # open it and offer to add this Git repository
npx kanban-shift@latest doctor     # check Windows, Git, Claude Code, Codex
```

On first run the launcher downloads `kanban-shift.exe` for this version from GitHub Releases into
`%LOCALAPPDATA%\KanbanShift\bin\<version>\` and verifies its SHA-256 against the checksum published inside this npm
package. Windows x64 only. Licensed under Apache-2.0.
