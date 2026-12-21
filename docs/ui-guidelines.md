# UI and UX Guidelines

KanbanShift uses a clean-room Claude-style pure-white developer workspace theme ([D3](decisions.md#d3-uiux-and-visual-identity), [D19](decisions.md#d19-apache-20-license-and-clean-room-development)): a pure-white light theme (`:root`) as the primary default, a Warm Charcoal dark theme (`.dark` on `<html>`), and a System option following `prefers-color-scheme`. Soft indigo (`--primary`) is reserved for primary actions, focus rings, and selected items.

## Design tokens

All theme tokens live in [`frontend/src/styles/index.css`](../frontend/src/styles/index.css) and are automatically verified for WCAG 2.x contrast in [`frontend/src/styles/contrast.test.ts`](../frontend/src/styles/contrast.test.ts).

| Token | Light — Pure White (`:root`, default) | Dark — Warm Charcoal (`.dark`) | Usage |
| --- | --- | --- | --- |
| `--background` | `#FFFFFF` | `#1B1A17` | App canvas background |
| `--surface` | `#F9F8F6` | `#22211D` | Sidebar, board column trays, secondary panels |
| `--card` | `#FFFFFF` | `#292823` | Ticket cards, settings cards, popovers |
| `--muted` | `#F3F2EE` | `#302E29` | Subtle fills, user chat bubbles, hover fills |
| `--border` | `#E8E6E0` | `#3A3832` | Decorative dividers and card borders |
| `--input` | `#78756E` | `#7D786C` | Form control borders (≥ 3:1 contrast) |
| `--foreground` | `#1A1918` | `#F2EFE6` | Primary text |
| `--muted-foreground` | `#5C5A55` | `#B3AEA2` | Secondary text, labels, metadata, placeholders |
| `--subtle-foreground` | `#78756E` | `#8E897E` | Icons or non-essential text ≥ 14px only |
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
  - Body, UI, and headings (`--font-sans` and `--font-serif`): **Inter** (`@fontsource/inter`) at `14px` / `1.65` line-height with `-0.015em` heading letter-spacing; metadata `13px`; never use font sizes below `12px`.
  - Code, keys, branches, diffs (`--font-mono`): **JetBrains Mono** (`@fontsource/jetbrains-mono`) at `12.5px`.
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

- **Top bar (`--layout-topbar: 52px`):** Logo, project switcher (with "Manage projects…"), branch selector, `Ctrl+K` search trigger, minimal connection status dot (with text on disconnect), theme toggle, and optional right-panel toggle.
- **Left icon rail (`--layout-rail: 64px`):** Fixed rail with Lucide icon and label underneath — **Board** (with warning attention count badge when tickets need user action), **Jira**, **Memory** (with pending review count badge when unverified learnings await review), **Usage**, spacer, and **Settings** pinned to the bottom. Clicking the `KanbanShift` brand logo in the top bar always returns to the **Board** view.
- **No bottom status bar:** System telemetry (RAM, active agents, queue length, version) lives under **Settings → Diagnostics**.
- **Board toolbar:** Contains `Board · Changes` tabs (with modified file count badge on `Changes`) and the `Filter` button. Global search lives in the `Ctrl+K` command palette, and model/effort controls live inside the Ticket Workspace composer and terminal info strip.
- **Clean Board view:** Displays the 8 accented workflow columns (`--layout-column: 296px`) without column overflow menus, without auto-opening the right sidebar on card clicks, and without an expanded bottom terminal dock. When background PTYs are active while on the Board, a slim floating `N terminals running` pill (`data-testid="running-terminals-pill"`) lets you jump straight back into the active ticket workspace.
- **Focused Ticket Workspace (`TicketWorkspaceOverlay`):** Clicking any ticket card opens a near-fullscreen Vibe-Kanban split workspace (`role="dialog"`) with a slim `44px` header (`← Board`, issue key & title, status chip, manual `Move to Plan` CTA when Explain is ready, copyable branch badge, desktop `Changes · Terminal · Both` mode toggles, collapsible `Info` drawer toggle, and `⋯` overflow menu including demoted `Custom launch…`):
  - **Left primary pane — Claude-style Chat (`TicketChatPane`):**
    - `ChatStream`: pure `--background` canvas with borderless Markdown assistant prose, right-aligned `--muted` user bubbles, single-line expandable tool-call and reasoning (`Thought`) rows, a single authoritative `LiveStepStream` for running workflow steps, and inline Explain-ready / approval / review-question banners.
    - `ChatComposer`: slim top strip with live diff stats pill (`N files +X -Y`), full `SessionStatsTrigger` (`Session statistics` popover), and `Terminal` quick-switch; `rounded-[24px]` pill composer with `+` menu (Insert ticket brief, Continue terminal in chat, Intent modes: Ask / Change code / Change scope), auto-growing textarea, circular Send/Stop button, and subtle footer with `ModelEffortPopover` and `PermissionModePopover`.
  - **Right workspace pane (`Changes` / `Terminal` / `Both`):**
    - `ChangesPanel`: single owner of ticket diff inspection, staging, commit message generation, commits, publish/push with secret review, and PR description copy/preview.
    - `AgentDock` (mounted once at a constant tree slot so PTY/xterm state is never dropped across mode switches): instant interactive terminal launch without a blocking launch modal, `Activity` / `Logs` / per-ticket terminal tabs with `AgentSummary` status icons, `Sessions ▾` resume popover, `SessionEndedBar`, and the `28px` `TerminalInfoStrip` embedding model/effort pickers, permission pill, copyable workspace/branch, context meter, compact `SessionStatsTrigger`, quota windows, elapsed clock, single contextual primary action, and `⋯` overflow menu.
  - **Collapsible `Info` drawer (`~320px`):** Hosts `TicketPanel` (step progress, summary rows, Jira requirements, linked issues, comments, and Advanced disclosure with Jira watcher, permissions settings link, version history, and step history) with `suppressLiveStream` so live step output is never duplicated.
- **Usage dashboard (`UsageView`):** Powertools-style 4-tab view (`Overview`, `Requests`, `Errors`, `Quota`) with period/provider/project filters, KPI sparkline cards, activity heatmap, model health strips, model/project/ticket breakdowns, recent turn/error logs, and subscription quota cards with on-demand refresh.
- **Settings hygiene:** Raw JSON configuration editors (`ProjectJsonEditor`) stay tucked behind an explicit `"Edit JSON"` toggle so forms remain clean and scannable; project permissions live strictly under **Settings → AI agent → Tools & permissions**.
- **Ticket Setup:** The first workflow start in a project asks for agents and workspace settings. Later tickets start from the project's defaults in a new worktree. A configured ticket returning from Backlog reuses its workspace after validation. Model overrides belong to individual tickets via `ModelEffortPopover` or `TerminalInfoStrip`.

### Workflow and terminal recovery

- In an idle workflow, show **Run Explain**, **Run Plan**, **Run Plan Review**, **Run Implement**, **Run tests**, **Run Code Review**, or **Move to Plan** as appropriate. Explain unmet prerequisites beside disabled actions.
- **Keep running** moves the terminal to **Sessions → Running in background**. **Show**, clicking the card, the floating `N terminals running` pill, and **Go to open terminal** restore that same tab. Active conversations offer **Open**.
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
  - Selected cards use a `1.5px` `--primary` border. Branch, AC count, Jira status, test/review status, version, and timestamps remain accessible via `aria-label`, the hover tooltip, and the ticket workspace Info drawer.
- **Icons and status:** Use **Lucide** icons only (no emoji). Status is always conveyed with icon + text, never color alone: Running (`Loader2` with spin), Waiting (`Hourglass`), Blocked (`AlertTriangle`), Needs you (`Hand`), Interrupted (`PauseCircle`), Passed/Approved (`CheckCircle2`), Failed/Rejected (`XCircle`), Delivery (`CircleDot` / `GitCommitHorizontal` / `CloudUpload`).

## Accessibility and keyboard interaction

- **Keyboard shortcuts:**
  - `J` / `K`: move focus between board cards in reading order.
  - `Enter` on a focused card: open the ticket workspace (or Ticket Setup Modal for an unconfigured Backlog ticket).
  - `Ctrl+K`: open the command palette (reaches all views, Settings sections, themes, and tickets).
  - `Ctrl+Shift+F`: open and focus the search bar in the active terminal (`Enter` / `Shift+Enter` navigate matches; `Esc` closes search and returns focus to the terminal).
  - `Alt+1`–`Alt+9`: focus a dock tab by index (`1` = Activity, `2` = Logs, `3`–`9` = terminal tabs).
  - ``Alt+` ``: toggle terminal dock collapse/expand.
  - `Esc`: close dialogs, popovers, menus, and the Ticket Workspace overlay, returning focus to the trigger.
- **Drag-and-drop alternative (WCAG 2.5.7):** Every board card provides a keyboard-accessible `"Move to…"` menu alongside pointer drag-and-drop.
- **Live announcements:** Real-time status updates announce through a contextual `role="status"` region rather than turning every badge into a live region.
- **Focus visibility:** `:focus-visible` renders a `2px` `--ring` outline with `2px` offset globally and is never suppressed.
