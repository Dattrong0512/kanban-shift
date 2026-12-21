# UI and UX Guidelines

KanbanShift uses a clean-room Warm Charcoal developer workspace theme ([D3](decisions.md#d3-uiux-and-visual-identity), [D19](decisions.md#d19-apache-20-license-and-clean-room-development)): a warm charcoal dark theme as the primary default (`.dark` on `<html>`), a warm paper light theme (`:root`), and a System option following `prefers-color-scheme`. Soft indigo (`--primary`) is reserved for primary actions, focus rings, and selected items.

## Design tokens

All theme tokens live in [`frontend/src/styles/index.css`](../frontend/src/styles/index.css) and are automatically verified for WCAG 2.x contrast in [`frontend/src/styles/contrast.test.ts`](../frontend/src/styles/contrast.test.ts).

| Token | Light — Warm Paper (`:root`) | Dark — Warm Charcoal (`.dark`, default) | Usage |
| --- | --- | --- | --- |
| `--background` | `#F7F5EF` | `#1B1A17` | App canvas background |
| `--surface` | `#FBFAF6` | `#22211D` | Sidebar, board column trays, secondary panels |
| `--card` | `#FFFFFF` | `#292823` | Ticket cards, settings cards, popovers |
| `--muted` | `#EFECE3` | `#302E29` | Subtle fills, user chat bubbles, hover fills |
| `--border` | `#E4E0D5` | `#3A3832` | Decorative dividers and card borders |
| `--input` | `#8F8A7E` | `#7D786C` | Form control borders (≥ 3:1 contrast) |
| `--foreground` | `#1C1B18` | `#F2EFE6` | Primary text |
| `--muted-foreground` | `#5F5C54` | `#B3AEA2` | Secondary text, labels, metadata, placeholders |
| `--subtle-foreground` | `#8A867B` | `#8E897E` | Icons or non-essential text ≥ 14px only |
| `--primary` | `#4B4FC0` | `#8E92F0` | Primary actions and selected state |
| `--primary-foreground` | `#FFFFFF` | `#16152A` | Text/icons on `--primary` |
| `--ring` | `#4B4FC0` | `#8E92F0` | Keyboard focus ring |
| `--link` | `#4B4FC0` | `#8E92F0` | Inline links |
| `--status-success` | `#2A7044` | `#7BC496` | Passed, approved, pushed |
| `--status-danger` | `#B4382F` | `#F08A80` | Failed, error, blocked, rejected |
| `--status-warning` | `#8C5810` | `#E3B25C` | Waiting for user, interrupted, uncommitted |
| `--status-running` | `#1F6F86` | `#6CC3D9` | Actively running agent or check |

### Contrast requirements

Automated Vitest checks (`contrast.test.ts`) enforce both light and dark themes:
- **Text:** ≥ 4.5:1 for `--foreground` and `--muted-foreground` on `--background`, `--surface`, `--card`, and `--muted`, and for `--primary-foreground` on `--primary`.
- **Non-text UI:** ≥ 3.0:1 for form control borders (`--input`), focus rings (`--ring`), and status icons (`--status-*`).
- Form inputs, selects, and textareas apply `border-color: var(--input)` unlayered so control boundaries always meet WCAG 1.4.11.

## Typography, radii, shadows, and motion

- **Fonts (self-hosted via Vite bundle, no CDN):**
  - Body and UI (`--font-sans`): **IBM Plex Sans** at `14px` / `1.55` line-height; metadata `13px`; never use font sizes below `12px`.
  - Headings (`--font-serif`): **Source Serif 4** (`@fontsource/source-serif-4`, weights `400` and `500` only), used strictly for headings.
  - Code, keys, branches, diffs (`--font-mono`): **JetBrains Mono** at `12.5px`.
  - Section labels use `13px` semibold sans in `--muted-foreground` rather than wide-tracked uppercase.
- **Radii (medium density):**
  - Cards and sub-panels (`--radius-card`): `12px`
  - Inputs (`--radius-input`): `10px`
  - Buttons and chips (`--radius-pill`, `--radius-badge`): `9999px` (pill)
  - Dialogs (`--radius-dialog`): `16px`
- **Shadows:**
  - Resting card (`--shadow-card`): `1px` `--border` + `0 1px 2px rgb(28 27 24 / 0.04)`
  - Dragged card (`--shadow-card-drag`): `0 8px 24px rgb(28 27 24 / 0.10)`
- **Motion:** Transitions stay within `150–200ms ease-out` with no decorative animation libraries. `@media (prefers-reduced-motion: reduce)` collapses animation and transition durations globally.

## Layout and navigation

- **Top bar (`--layout-topbar: 52px`):** Logo, project switcher (with "Manage projects…"), branch selector, `Ctrl+K` search trigger, minimal connection status dot (with text on disconnect), theme toggle, and right-panel toggle.
- **Left icon rail (`--layout-rail: 64px`):** Fixed rail with Lucide icon and label underneath — **Board** (with warning attention count badge when tickets need user action), **Jira**, **Memory** (with pending review count badge when unverified learnings await review), **Usage**, spacer, and **Settings** pinned to the bottom. Clicking the `KanbanShift` brand logo in the top bar always returns to the **Board** view.
- **No bottom status bar:** System telemetry (RAM, active agents, queue length, version) lives under **Settings → Diagnostics**.
- **Board toolbar:** Contains `Board · Changes` tabs (with modified file count badge on `Changes`), `Filter` button, and when a ticket is selected, a compact `Model` control beside `Filter` (`Model · Default` when unset; custom coding/review model and effort apply to the next structured step without restarting open terminals). Global search lives in the `Ctrl+K` command palette.
- **Right ticket panel (Board view only):** Default `480px`, resizable between `360px` and `760px`, with a sticky header (contextual primary action, `Open terminal` / `Hand back to workflow`, and `⋯` overflow menu) and an uncluttered **Overview**-only body (step progress, Needs your input, Plan/Tests/Code review summary rows, Jira requirements, Git delivery at Done, and Advanced disclosure). Hidden on **Jira**, **Usage**, and **Settings**.
- **Bottom terminal dock (Board view):** Sits below the Board/Changes canvas, resizable vertically (with double-click maximize/restore on the top grip) and collapsible down to its tab bar; dock height, collapsed state, and active tab persist per project in `localStorage`. Starting a structured step without launching a PTY focuses the `Logs` tab, which embeds `LiveStepStream` for real-time readable Summary/Questions and waiting status.
  - **Tab bar (`DockTabBar`):** `Activity` | `Logs` | per-ticket terminal tabs (`[status-icon] <KEY> · <Provider> [×]` for coding terminals and `<KEY> · <Provider> review [×]` for read-only review sessions) | `+` quick-launch | `Sessions ▾` (resumable session history dropdown ordered newest first, driven by server-assessed `resume.state`) | `⤢` (maximize/restore) | `⌄` (collapse). Below `1100px`, the tab list scrolls horizontally without overlapping right-side controls. Broadcast input toggle lives in the `⋯` overflow menu; the tab bar shows a `Broadcast · N tabs` pill only while broadcast is enabled.
  - **Activity-driven tab icons:** Tab icons, tooltips, and `aria-label`s reflect live `AgentSummary` activity rather than process liveness alone — `Working` (spinning `Loader2`), `Needs you` (`Hand` in `--status-warning`), `Your turn` (`MessageSquare` when idle and awaiting user reply), `Resumable` (`RotateCcw` when interrupted or ended and resumable), and `Failed` (`XCircle` in `--status-danger`).
  - **Terminal surface (`TerminalSurface`):** Lazy-loaded xterm.js WebGL surface (with automatic DOM fallback) taking all remaining vertical height, with an inline `Ctrl+Shift+F` search bar wired to `SearchAddon`.
  - **Bottom info strip (`TerminalInfoStrip`, `28px`):** Replaces the top terminal header bar with a compact single-row footer: clickable `Model ▾` and `Effort ▾` pickers (confirming before replacing an actively working session atomically while preserving the CLI session), permission mode pill (`Accept edits`, `Read-only`, `Full access`, `Default`), branch badge with copy workspace path button (`⎇ <branch> ⧉`), segmented context meter (`Context ▰▰▰▱ 53%`, warning tone above 70%), subscription quota windows (`5h 20% · 7d 8%`, warning above 70% and danger above 90% with reset-time tooltip), isolated elapsed clock (`TerminalElapsedClock`), one contextual primary action (`Hand back to workflow`, `Resume session`, or `Sign in`), and a `⋯` overflow menu (`Search`, `Clear`, `Copy workspace path`, `Broadcast`, `New session`, `Stop agent`, plus a `"Colors are limited"` diagnostic note when WebGL falls back to DOM). Below `1100px`, secondary metadata folds into a compact `+N` popover button so the strip never wraps or clips.
  - **Ended session bar (`SessionEndedBar`):** When a terminal ends or is interrupted, its scrollback stays readable and a bottom action bar offers `Session ended · Resume session · New session · Close`.
  - Clicking an active/configured card selects its Overview on the right and focuses its interactive terminal tab in the bottom dock (auto-expanding the dock if collapsed).
- **Ticket Setup:** The first workflow start in a project asks for agents and workspace settings. Later tickets start from the project's defaults in a new worktree. A configured ticket returning from Backlog reuses its workspace after validation. Model overrides belong to individual tickets. Explicit terminal setup and recovery are available when needed.
- **Kanban board (`--layout-column: 296px`):** Horizontally scrollable `--surface` column trays (`12px` radius) with `1px` `--border`, a `3px` top accent border per workflow stage, accent-colored Lucide icon, monospace count pill, and `⋯` column menu; empty columns display a single muted `"No tickets"` line. Dragged cards render in a `document.body` portal `DragOverlay` with `zIndex={9999}` and `pointer-events-none` so no column or container ever clips them.

### Workflow and terminal recovery

- In an idle workflow, show **Run Explain**, **Run Plan**, **Run Plan Review**, **Run Implement**, **Run tests** or **Run Code Review** as appropriate. Explain unmet prerequisites beside disabled actions. Keep the writer controls in the header only.
- **Keep running** moves the terminal to **Sessions → Running in background**. **Show**, clicking the card and **Go to open terminal** restore that same tab. Active conversations offer **Open**.
- Start the dock at 45% of the viewport height with room for at least 18 terminal rows where the viewport permits. Preserve the user's saved height. Keep replacement tabs in place and provide scroll controls and **Close ended tabs**.
- Display **Your turn** while waiting for the first transcript activity. Use **Working** only when a turn is active.

## Components and patterns

- **Shared primitives (`frontend/src/shared/ui/`):**
  - `Button`: `primary`, `secondary`, `ghost`, and `icon` variants (`36px` height, pill radius); icon-only buttons require `aria-label` and `title`.
  - `Chip`: pill badge combining a status-colored Lucide icon with ink-colored text.
  - `Field`: persistent visible label with inline error message directly below the control.
  - `Tabs` / `TabPanel`: at most four tabs (`MaxFourTabs`), active tab indicated with a `2px` `--primary` underline.
  - `Card` (`CardHeader`, `CardTitle`), `Disclosure` (collapsible Advanced sections), `CommandPalette`, `FullAccessConfirmDialog`, `Markdown`, `AnsiText`, `QuotaMeter`, and `ResizeHandle`.
- **Board ticket cards (max 3 lines):**
  1. Monospace issue key, issue type icon, and priority icon (High / Highest / Blocker / Critical only).
  2. Title (`14px` medium, clamped to 2 lines).
  3. One status or reason `Chip` (or on Done cards, a single Git delivery `Chip`: `Uncommitted`, `Committed`, or `Pushed`) plus the provider icon.
  - Selected cards use a `1.5px` `--primary` border. Branch, AC count, Jira status, test/review status, version, and timestamps remain accessible via `aria-label`, the hover tooltip, and the ticket panel.
- **Icons and status:** Use **Lucide** icons only (no emoji). Status is always conveyed with icon + text, never color alone: Running (`Loader2` with spin), Waiting (`Hourglass`), Blocked (`AlertTriangle`), Needs you (`Hand`), Interrupted (`PauseCircle`), Passed/Approved (`CheckCircle2`), Failed/Rejected (`XCircle`), Delivery (`CircleDot` / `GitCommitHorizontal` / `CloudUpload`).

## Accessibility and keyboard interaction

- **Keyboard shortcuts:**
  - `J` / `K`: move focus between board cards in reading order.
  - `Enter` on a focused card: open or focus the ticket terminal (or select the ticket overview).
  - `Ctrl+K`: open the command palette (reaches all views, Settings sections, themes, and tickets).
  - `Ctrl+Shift+F`: open and focus the search bar in the active terminal (`Enter` / `Shift+Enter` navigate matches; `Esc` closes search and returns focus to the terminal).
  - `Alt+1`–`Alt+9`: focus a dock tab by index (`1` = Activity, `2` = Logs, `3`–`9` = terminal tabs).
  - ``Alt+` ``: toggle terminal dock collapse/expand.
  - `Esc`: close dialogs, popovers, and menus, returning focus to the trigger.
- **Drag-and-drop alternative (WCAG 2.5.7):** Every board card provides a keyboard-accessible `"Move to…"` menu alongside pointer drag-and-drop.
- **Live announcements:** Real-time status updates announce through a contextual `role="status"` region rather than turning every badge into a live region.
- **Focus visibility:** `:focus-visible` renders a `2px` `--ring` outline with `2px` offset globally and is never suppressed.
