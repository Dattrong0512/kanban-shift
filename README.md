<div align="center">

<img src="frontend/public/favicon.svg" alt="KanbanShift logo" width="72" height="72" />

# KanbanShift

**Shift Jira tickets into verified code, with the AI agent you already use.**

[![CI](https://img.shields.io/github/actions/workflow/status/Dattrong0512/kanban-shift/ci.yml?branch=main&style=flat-square&label=CI&logo=githubactions&logoColor=white)](https://github.com/Dattrong0512/kanban-shift/actions/workflows/ci.yml?query=branch%3Amain)
[![Release](https://img.shields.io/github/v/release/Dattrong0512/kanban-shift?style=flat-square&label=release)](https://github.com/Dattrong0512/kanban-shift/releases/latest)
[![License](https://img.shields.io/github/license/Dattrong0512/kanban-shift?style=flat-square)](LICENSE)

[![KanbanShift 30-second demo preview showing Chat, the seven-column Jira-only Board, Quick view, Ticket Workspace, Jira import, command palette, and dark theme](docs/media/demo.webp)](https://raw.githubusercontent.com/Dattrong0512/kanban-shift/main/docs/media/demo.mp4)

[![Download for Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0A84D8?style=for-the-badge&logo=data:image/svg%2bxml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAyNCAyNCI%2BPHBhdGggZmlsbD0iI2ZmZiIgZD0iTTMgM2g4LjV2OC41SDN6TTEyLjUgM0gyMXY4LjVoLTguNXpNMyAxMi41aDguNVYyMUgzek0xMi41IDEyLjVIMjFWMjFoLTguNXoiLz48L3N2Zz4%3D)](https://github.com/Dattrong0512/kanban-shift/releases/latest)
[![Download for macOS](https://img.shields.io/badge/macOS-15%2B%20Apple%20silicon%20%26%20Intel-111111?style=for-the-badge&logo=apple&logoColor=white)](https://github.com/Dattrong0512/kanban-shift/releases/latest)

<kbd><img src="docs/media/agents/claude-code.svg" alt="" width="16" height="16" /> Claude Code</kbd> &nbsp;
<kbd><img src="docs/media/agents/codex.svg" alt="" width="16" height="16" /> Codex</kbd> &nbsp;
<kbd><img src="docs/media/agents/antigravity.svg" alt="" width="16" height="16" /> Antigravity</kbd> &nbsp;
<kbd><img src="docs/media/agents/gemini-cli.svg" alt="" width="16" height="16" /> Gemini CLI</kbd>

**[Download](https://github.com/Dattrong0512/kanban-shift/releases/latest) · [Install guide](docs/release/INSTALL.md)**

</div>

## Features

- **Chat-first workspace and project chats.** Fresh opens land on a single-agent project **Chat** with six primary destinations (**Chat**, **Jira**, **Board**, **Agents**, **Usage**, **Settings**) plus contextual **Memory** (`Ctrl+K` or Chat top bar). Chat directly in a project folder before connecting Jira or importing a ticket, with optional shared Claude Code or Codex terminal support.
- **Jira-only tickets, from Backlog to Done.** Import tickets read-only from Jira via Atlassian Remote MCP (`IIssueTrackerAdapter` is the seam for future trackers — see [D28](docs/decisions/D28-jira-only-tickets.md)). An agent explains, plans and writes the code, and you approve the plan.
- **Board quick view and action queue.** Filter tickets by status, inspect cards in-place with **Quick view**, and jump straight to pending approvals or questions from the **Needs you** strip.
- **Lead side chat with approval gates.** Ask read-only questions while a ticket's workflow runs. Proposed code or scope changes run only after explicit approval of the exact hash at a safe point.
- **Verified before Done.** Your tests, an independent AI review and a formal check must pass on the exact current code.
- **One agent or a team.** A Lead with up to ten workers, each in its own Git worktree.
- **Project automation.** Import hooks and skills for review. Run trusted lifecycle hooks or apply a skill in Claude Code, Codex, or Gemini CLI chat.
- **Dark and light themes, English and Vietnamese.** Follow ticket progress by workflow color, switch themes from the status bar, and choose English or Vietnamese (`en`/`vi`) during setup or in **Settings → General**.
- **Optional offline dictation.** On-device `whisper.cpp` speech-to-text in the project chat composer (requires local `whisper-cli` and a multilingual GGML model; no browser speech fallback).
- **Work goes on.** Close the window: workflows and terminal agents keep running. Open it again and you are back in the same session.
- **Chat and terminal in one.** Both views show the same Claude Code or Codex process, live.
- **One writer at a time.** Pause a workflow at a safe point, change something in the chat, then resume.
- **A workspace, not a window zoo.** Split tabs for chat, terminal, files, diffs and tests, with a Monaco editor.
- **Review like a pull request.** Comment on lines and send everything to the agent at once.
- **Git, pull requests and CI.** Publish, sync, fix failed checks with AI and merge on GitHub or GitLab. Nothing is pushed or merged without your click.
- **Evidence you can check.** Test results, screenshots, videos and traces, and Browser QA of your running app.

[All features](FEATURES.md)

## Demo

Click the preview at the top to watch the 30-second Jira-only UI demo ([`docs/media/demo.mp4`](docs/media/demo.mp4), 1450×850 H.264 `yuv420p`, `30s` at 30 fps, ~1.3 MB), previewed inline via [`docs/media/demo.webp`](docs/media/demo.webp) (880×516 animated WebP, 3 fps, ~360 KB). Recorded with Playwright against mocked local API data (no live backend, Jira account, or user data), it walks through the project **Chat** composer, the seven-column **Board**, **Needs you**, filters, **Quick view**, the Ticket Workspace (**Chat**, **Plan**, **Files**, **Changes**, **Git**), the Jira setup empty state and import view, the command palette, and the dark theme. The demo reflects the current `main` source tree and may include UI changes not yet in the latest published installer linked below.

## Install

1. Download the file for your computer from [the latest release](https://github.com/Dattrong0512/kanban-shift/releases/latest):

   | Computer | File ends with | Size |
   |---|---|---|
   | Windows 10 or 11, x64 | `win-x64.exe` | 198 MB |
   | Mac with Apple silicon, macOS 15+ | `mac-arm64.dmg` | 234 MB |
   | Mac with Intel, macOS 15+ | `mac-x64.dmg` | 249 MB |

2. Have Git and one signed-in agent CLI ready. KanbanShift checks both at the start. Everything else is in the installer, also Playwright, Z3 and Node.js.
3. Connect Jira, import a ticket and press **Start ticket**.

**First start:** the installers are not signed yet, so Windows and macOS ask once. The [install guide](docs/release/INSTALL.md#2-install) shows what to click and how to check the download.

**Updates** appear in the status bar and as a desktop notification when a new version is found. Open the arrow icon or **Settings → Updates** to see the changelog. Windows supports **Update & Restart**. On macOS, use the release download.

**From `npx kanban-shift` or the portable program:** stop it, then install the desktop app. Your tickets are there. Version 0.13 is the first one that comes only as this app: see [what is new](CHANGELOG.md#0130).

## How it works

[![Ticket workflow from Backlog to Done, with the ways back and the points that wait for you](docs/media/workflow-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#workflow)

"Verified" means that these checks passed on this exact code. Tests can miss a case and the reviewer is an AI, so read the diff before you merge.

## Architecture

[![The desktop window, the local backend and the terminal daemon, with Jira, the agent CLIs, Git and SQLite](docs/media/architecture-preview.png)](https://dattrong0512.github.io/kanban-shift/guide.html#architecture)

Three programs in one installer: the window, the backend that runs your workflows, and the daemon that keeps the terminals. The window and the backend can restart while the agents in the terminals go on.

## Privacy & Security

- **Local-first.** The backend listens only on `127.0.0.1`. Tickets, plans, chats and results stay in SQLite on your computer.
- **No KanbanShift account, server or telemetry.** What an agent reads goes to its provider, with your own sign-in.
- **Jira is read-only.** KanbanShift never comments, edits or moves an issue.
- **Secrets stay in the system.** Jira and provider keys are in Windows Credential Manager or the macOS Keychain, never in the database, and are removed from logs.
- **You decide what leaves.** No commit, push or merge without your click. Workflow agents are blocked from doing it.

[Security policy](SECURITY.md) · [Local API](docs/decisions/D12-local-api-security-and-single.md) · [Agent permissions](docs/decisions/D15-two-layer-agent-permission-policy.md)

## Local Development

```powershell
# Backend build
dotnet build kanban-shift.slnx

# Frontend dev server
cd frontend; npm ci; npm run dev

# Terminal daemon build
cd terminal-daemon; npm ci; npm run build

# Desktop window (Electron)
cd desktop; npm ci; npm run start

# Publish backend + built web app
dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish
```

## Verification

```powershell
.\tools\verify.ps1                 # frontend, terminal daemon, desktop and backend
.\tools\verify.ps1 -Scope web      # frontend lint, typecheck, unit tests, build
.\tools\verify.ps1 -Scope desktop  # terminal daemon and desktop typecheck and tests
.\tools\verify.ps1 -Scope dotnet   # whitespace format check, Release build and tests
.\tools\verify.ps1 -E2E            # also run browser and desktop-window E2E tests (KANBANSHIFT_E2E=1)
```

Logs are written to `.artifacts/verify/<step>.log`. Run `.\tools\clean.ps1` to remove `.artifacts/`, `bin/` and `obj/` (add `-NodeModules` to remove `node_modules/`).

## Known Limitations

- **Jira-only ticket source.** Tickets are imported read-only from Jira via Atlassian Remote MCP (automated tests and demos use mocked/fake Jira data).
- **Offline dictation model setup.** Local dictation uses a user-installed `whisper.cpp` binary (`whisper-cli.exe` on Windows, `whisper-cli` on macOS on an absolute `PATH`, plus `/opt/homebrew/bin` and `/usr/local/bin` on macOS) and requires a multilingual GGML model (English-only `.en` models are rejected). Import a local model with its expected SHA-256 checksum, or confirm the one-time download of the pinned `ggml-base.bin` (~148 MB). No browser online speech recognition fallback is used.
- **Platform-specific and opt-in tests.**
  - `desktop/test/installer.e2e.ts` (NSIS installer and language flow) runs only on Windows with `KANBANSHIFT_E2E=1`.
  - `desktop/test/window.e2e.ts` runs only with `KANBANSHIFT_E2E=1` and a desktop environment that can launch Electron.
  - `desktop/test/dictation.live.ts` (`npm run test:live` in `desktop/`) is opt-in and requires a local `whisper-cli`, model file, SHA-256 checksum, sample PCM audio and expected transcript.
- **Project chats without a ticket.** Checkpoints are not supported yet, and approvals apply once or for the project. Gemini CLI and Antigravity CLI use structured chat without a shared terminal view.
- **Installers and platforms.** Installers are unsigned, so macOS auto-update opens the release download link until signing is configured. Linux and Windows ARM64 support are deferred.

## More

[Jira setup](docs/jira.md) · [CLI versions](docs/cli-compatibility.md) · [Automation](docs/automation.md) · [Decisions](docs/decisions.md) · [Changelog](CHANGELOG.md) · [Contributing](CONTRIBUTING.md) · [Apache-2.0](LICENSE)
