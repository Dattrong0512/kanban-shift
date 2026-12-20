# KanbanShift

KanbanShift turns Jira tickets into tested, reviewed changes on your Windows machine. It runs your installed Claude Code, Codex, or Gemini CLI and keeps each ticket in a Git worktree or local branch.

## Install and launch

You need Windows 10 or 11 x64, Git, and a supported agent CLI. To launch through npm, install Node.js 18 or later and run this command.

```powershell
npx kanban-shift
```

For a portable install, download the Windows x64 ZIP, verify it against `SHA256SUMS.txt`, and run `kanban-shift.exe`. The executable includes the browser UI and the .NET runtime. [GitHub Releases](https://github.com/Dattrong0512/kanban-shift/releases) · [Installation guide](docs/release/INSTALL.md)

On the first interactive launch with the default data folder, KanbanShift creates **KanbanShift** on your Windows desktop. Double-click it to open the app again. For npm installs, the shortcut opens the locally cached executable. Stop KanbanShift before launching a newer npm version to refresh the shortcut.

| Command | What it does |
| --- | --- |
| `kanban-shift` | Start the server and open the browser |
| `kanban-shift .` | Open the browser and offer to add the current repository |
| `kanban-shift doctor` | Check Git, agent CLIs, and Windows settings |
| `kanban-shift status` | Check whether the server is running |
| `kanban-shift stop` | Stop the server |

## Explore the workflow and architecture

This diagram follows a Jira ticket through implementation, verification, and delivery.

```mermaid
flowchart TD
    Backlog["Backlog"] -->|Start ticket| Explain["Explain"]
    Explain -->|Acceptance criteria ready| Plan["Plan"]
    Explain -->|Missing criteria| Confirm["Confirm acceptance criteria"]
    Confirm --> Plan
    Plan --> PlanReview["Plan Review"]
    PlanReview -->|Approved| Implement["Implement"]
    PlanReview -->|Changes requested| Plan
    Implement --> Testing["Testing"]
    Testing -->|Required checks pass| Review["Code Review"]
    Testing -->|Checks fail| Implement
    Review -->|Changes requested| Implement
    Review -->|Approved on the verified fingerprint| Done["Done"]
    Done -->|User chooses to deliver| Delivery["Commit, merge, or push from Changes"]
    Done -->|Workspace content changes| Recheck["Testing waits for the user"]
    Recheck -->|Run checks| Testing
```

A review question can pause the workflow for your answer. The [interactive HTML guide](docs/guide.html) lets you try the transitions and explore the architecture. Open the file in your browser from a local checkout.

The **Terminal Dock** opens Claude Code and Codex in the ticket workspace. **Memory** is where you review knowledge and search redacted conversations. **Usage** shows token counts and subscription quotas. [Jira setup](docs/jira.md) · [Supported CLIs](docs/cli-compatibility.md) · [Feature history](FEATURES.md)

## Local data

KanbanShift stores its database and settings under `%LOCALAPPDATA%\KanbanShift`. Set `KANBANSHIFT_HOME` to use another data folder. New Git worktrees sit beside the project repository. Windows Credential Manager holds Jira credentials and configured provider API keys. [Architecture decisions](docs/decisions.md) · [Security](SECURITY.md)

## Build from source

Install .NET SDK 11 and Node.js 22. Run these commands at the repository root.

```powershell
dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish
.\.artifacts\publish\kanban-shift.exe
```

C# code lives in [backend/](backend/), React code in [frontend/](frontend/), and backend tests in [tests/](tests/). [Contributing](CONTRIBUTING.md) · [Agent instructions](AGENTS.md) · [Changelog](CHANGELOG.md)

KanbanShift is licensed under the [Apache License 2.0](LICENSE).
