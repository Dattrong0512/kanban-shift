# UI and UX Guidelines

KanbanShift uses a calm, warm workspace theme ([D3](decisions.md#d3-uiux-and-visual-identity), [D19](decisions.md#d19-apache-20-license-and-clean-room-development)): a light theme (`:root`, the default) with a white canvas and warm off-white surfaces, a warm charcoal dark theme (`.dark` on `<html>`), and a System option following `prefers-color-scheme`. Theme selection persists under `localStorage['kanbanshift.theme.v2']` (ignoring legacy `kanbanshift.theme`, and booting via `initTheme()` without stamping default `'light'`). Clay (`--primary`: `#B4532F` light / `#DF8463` dark) is reserved for primary actions, focus rings, and selected items.

## Design tokens

All theme tokens live in [`frontend/src/styles/index.css`](../frontend/src/styles/index.css) and are automatically verified for WCAG 2.x contrast in [`frontend/src/styles/contrast.test.ts`](../frontend/src/styles/contrast.test.ts).

| Token | Light (`:root`, default) | Dark (`.dark`) | Usage |
| --- | --- | --- | --- |
| `--background` | `#FFFFFF` | `#262624` | App canvas & primary Chat pane background |
| `--surface` | `#FAF9F7` | `#1F1E1D` | Sidebars, navbar, board column trays, diff feed canvas |
| `--card` | `#FFFFFF` | `#30302E` | Ticket cards, diff file cards, Git sidebar cards, popovers |
| `--muted` | `#F0EEE9` | `#3A3936` | Subtle fills, user chat bubbles, active sidebar rows, hover fills |
| `--border` | `#E5E3DC` | `#42413D` | Crisp hairline dividers and card borders |
| `--input` | `#7A7871` | `#918F87` | Form control borders (≥ 3:1 contrast) |
| `--foreground` | `#141413` | `#FAF9F5` | Primary text and headings |
| `--text-normal` | `#2B2A27` | `#DAD8D0` | Body prose and assistant Markdown |
| `--muted-foreground` | `#5F5D56` | `#B0AEA5` | Secondary text, labels, metadata, placeholders |
| `--subtle-foreground` | `#76746C` | `#8F8D85` | Icons or non-essential text ≥ 14px only |
| `--primary` | `#B4532F` | `#DF8463` | Primary actions, focus rings, and active indicator |
| `--primary-foreground` | `#FFFFFF` | `#241510` | Text/icons on `--primary` |
| `--ring` | `#B4532F` | `#DF8463` | Keyboard focus ring |
| `--link` | `#A34724` | `#E39A80` | Inline links |
| `--status-success` | `#1C7541` | `#7BC496` | Passed, approved, pushed, diff additions |
| `--status-danger` | `#BF2C2C` | `#F08A80` | Failed, error, blocked, rejected, diff deletions |
| `--status-warning` | `#95570A` | `#E3B25C` | Waiting for user, interrupted, uncommitted |
| `--status-running` | `#1F6F86` | `#6CC3D9` | Actively running agent or check |
| `--column-explain` / `--column-plan` | `#1F5BBF` / `#7A3FC4` | `#7FB0F5` / `#C0A0F5` | Board header accents of Explain and Plan |
| `--tint-blue` / `violet` / `amber` / `teal` / `green` | `#E6EEFD` / `#F1EAFD` / `#FDF2DD` / `#DFF4F6` / `#E1F6E8` | `#22304A` / `#33284A` / `#3A2F1C` / `#1D353B` / `#1F3628` | Board column headers and card status |
| `--diff-add-bg` / `--diff-add-word` | `#DDF3D8` / `#A9DB9B` | `#20361D` / `#2D4D28` | Diff added lines and changed words |
| `--diff-del-bg` / `--diff-del-word` | `#FFDEDE` / `#FFBABA` | `#4B1C1C` / `#7A2C2C` | Diff removed lines and changed words |

`@pierre/diffs` draws every diff. Its look is set in two places: the backgrounds, font and line height in `.diff-code` (`index.css`), and the code colors in `features/git/diffTheme.ts`, as in Visual Studio. The library needs plain values there, so they are not tokens. `contrast.test.ts` checks each of them on every diff background. The build keeps only the languages in `diffLanguages.ts`; other files show as plain text.

### Contrast requirements

Automated Vitest checks (`contrast.test.ts`) enforce both light and dark themes:
- **Text:** ≥ 4.5:1 for `--foreground` and `--muted-foreground` on `--background`, `--surface`, `--card`, and `--muted`, and for `--primary-foreground` on `--primary`.
- **Non-text UI:** ≥ 3.0:1 for form control borders (`--input`), focus rings (`--ring`), and status icons (`--status-*`).
- Form inputs, selects, and textareas apply `border-color: var(--input)` unlayered so control boundaries always meet WCAG 1.4.11.

## Typography, radii, shadows, and motion

- **Fonts (self-hosted via Vite bundle, no CDN):**
  - Body, UI, and headings (`--font-sans` and `--font-serif`): **Inter** (`@fontsource/inter`), headings with `-0.015em` letter-spacing.
  - Code, keys, branches, paths, diffs (`--font-mono`): **JetBrains Mono** (`@fontsource/jetbrains-mono`).
  - Six text sizes, defined in `index.css`. `typeScale.test.ts` rejects any other size:

    | Class | Size / line | Use |
    | --- | --- | --- |
    | `text-meta` | 13 / 18 | Times, labels, hints |
    | `text-ui` | 14 / 20 | Buttons, menus, lists |
    | `text-body` | 16 / 26 | Chat, plan, ticket text |
    | `text-title` | 18 / 26 | Pane and dialog titles |
    | `text-heading` | 22 / 30 | Page and plan titles |
    | `text-code` | 13.5 / 20 | Code, diffs, branches |

  - Reading text is at most about `760px` wide.
  - Section labels use semibold `text-meta` in `--muted-foreground` rather than wide-tracked uppercase.
- **Radii:**
  - Controls and icon buttons (`--radius-control`, `rounded-md`): `8px`
  - Cards and sub-panels (`--radius-card`, `rounded-lg`): `12px`
  - Inputs (`--radius-input`): `10px`
  - Pills and badges (`--radius-pill`, `--radius-badge`): `9999px`
  - Dialogs (`--radius-dialog`): `20px`
- **Shadows:**
  - Resting card (`--shadow-card`): `1px` `--border` + `0 1px 2px rgb(28 27 24 / 0.04)`
  - Dragged card (`--shadow-card-drag`): `0 8px 24px rgb(28 27 24 / 0.10)`
  - Chat composer (`--shadow-composer`): `0 2px 14px rgb(28 27 24 / 0.07)`
- **Motion:** Transitions stay within `150–200ms ease-out` with no decorative animation libraries. `@media (prefers-reduced-motion: reduce)` collapses animation and transition durations globally.

## Layout and navigation

- **Top bar (`--layout-topbar: 52px`):** Logo, project switcher (with "Manage projects…"), branch selector, `Ctrl+K` search trigger, minimal connection status dot (with text on disconnect), theme toggle, and optional right-panel toggle.
- **Left icon rail (`--layout-rail: 64px`):** Fixed rail with Lucide icon and label underneath — **Board** (with warning attention count badge when tickets need user action), **Jira**, **Memory**, **Usage**, spacer, and **Settings** pinned to the bottom. Clicking the `KanbanShift` brand logo in the top bar always returns to the **Board** view.
- **No bottom status bar:** System telemetry (RAM, active agents, queue length, version) lives under **Settings → Diagnostics**.
- **Board toolbar:** Contains `Board · Changes` tabs (with modified file count badge on `Changes`) and the `Filter` button. Global search lives in the `Ctrl+K` command palette, and model/effort controls live inside the Ticket Workspace composer and terminal info strip.
- **Clean Board view:** Displays the 8 accented workflow columns (`--layout-column: 296px`) without column overflow menus or an expanded bottom terminal dock. A single click previews the ticket on the right without changing the saved panel preference. When background PTYs are active while on the Board, a slim floating `N terminals running` pill (`data-testid="running-terminals-pill"`) lets you jump straight back into the active ticket workspace.
- **Focused 4-Zone Ticket Workspace (`TicketWorkspaceOverlay`):** Double-clicking a ticket card opens a full-viewport (`fixed inset-0`) workspace (`role="dialog"`):
  - **Zone 0 — Slim `36px` `WorkspaceNavbar`:** `← Board`, issue key & title, status chip (**Needs you** wins over the step), centered copyable branch label, contextual Diff controls (`Split | Unified`, `Collapse/Expand All`) when Changes is active, 4 pane toggles (`Workspaces sidebar | Chat | Main pane | Right sidebar`), direct Light/Dark theme toggle, and `⋯` overflow menu (`Open in CLI`, demoted `Custom launch…`, Refresh Jira, Move back to…, Remove worktree/ticket).
  - **Zone 1 — Collapsible `260px` `WorkspaceLeftSidebar`:** Searchable Workspaces list for instant ticket switching without closing the workspace (auto-collapsed on `<= 1600px` viewports while right-main is open).
  - **Zone 2 — Center-Left Claude Chat (`TicketChatPane`):**
    - `ChatStream`: pure `--background` canvas with hybrid virtualization, borderless Markdown assistant prose, right-aligned `--muted` user bubbles, one quiet line for everything the agent did between two messages (*Edited app.ts, ran 7 commands +12 −3*) that opens the single calls and thoughts, a single authoritative `LiveStepStream`, queued follow-up cancellation banner, one row per finished step and per request to the workflow, and `ChangedFilesCard` at the end: the files that differ in Git right now with their line counts. It updates while the agent works, and a file opens in **Changes**.
    - `ChatDock`: stays above the composer and never scrolls. Shows permission requests, the running step with **Stop**, *Plan is ready for review* with **Open Plan**, *Explain is ready* as one line with **Open Plan**, and every blocked step with its reason and at least one way out.
    - `ChatComposer`: one white, rounded card with an auto-growing textarea, the `+` menu (Insert ticket brief, Continue terminal in chat, Intent modes: Ask / Change code / Change scope), `ModelEffortPopover`, `PermissionModePopover`, `SessionStatsTrigger` and a square send button with an arrow that also works while a turn or step runs. A quiet row below it has the changed files and `Open in CLI`.
  - **Zone 3 — Main pane, five tabs.** It opens the tab of the current step; a tab the user picked stays until the next step change.
    - **Plan** (`PlanWorkspace`): when Explain is ready, its questions with **Move to Plan** (the tab opens by itself unless the user picked another one; drafts are kept); then the plan, its reviews and review questions, with **Request changes** and **Approve** always visible at the bottom.
    - **Changes**: test and code review results above `MultiFileDiffFeed` (lazily loaded). It looks like the compare window of an IDE: side by side on wide screens, full-width red and green lines with + and − next to the line number, code colors, changed words marked, and a hatched gap where the other side has no line. Whitespace changes are changes. The bar between two changes opens the hidden lines. The bar on top has ↑ ↓ for the changes, the totals, **Stage all** and **Undo all**; each file header has its change count, **Edit**, **Stage** and **Undo**. **Edit** or a double-click on a line edits the file in the diff; then the header shows *Unsaved*, **Cancel** and **Save** (`Ctrl+S`). `Esc` ends an edit only when nothing was typed. A refused save keeps the text and says why. The project's **Changes** view uses the same rows and colors.
    - **Verification** (`TestWorkspace`): opens at the Testing step. What needs a decision comes first, then a summary of the three kinds of test, the latest run, the acceptance criteria, formal verification and browser QA.
    - **Ticket** (`TicketPanel`): step progress, Explain, requirements, linked issues, comments, and Advanced. Advanced holds the **Activity** timeline (one item per step: status in words, relative time, duration, and an icon-only terminal button on hover or focus) and, from the second ticket version on, **Versions**.
    - **Terminal** (`WorkspaceTerminalPanel`): this ticket's terminals only. **New shell** starts a lock-free PowerShell shell and **Open in CLI** opens the agent; opening the tab starts nothing.
  - **Zone 4 — `WorkspaceRightSidebar`** (`300px`, resizable `240–480px`):
    - `Files`: folder-first `FileTree` with filter, `+A -D` counts, and scroll sync with Changes. Nested Git repositories are not counted.
    - `Git Changes` (`GitPanel`) takes the whole zone once the checkouts are known. Its pickers (**Show**, checkout, branch) share one quiet look: icon, one name, chevron, and a small list (`OptionPicker`). The closed checkout picker shows only the folder name; ticket, branch, *in use* and *folder missing* are small text in the list. One checkout is plain text. **Main** is hidden while the base branch is shown. Changed files are a tree below the path of the checkout; folders with one child share a row, and the status letter is at the right. Every file has **Undo** and **Stage**; folders and sections have them for all files inside. Undo always asks first. A picked file without a diff gets a one-line reason in the Changes tab.
    - `Git`: `RightSidebarGitCard` with commit, push, merge, sync, revert, and the working branch. Actions that cannot work are hidden: Merge and Sync on the base branch, Clean up outside a worktree.
- **Charts:** every chart answers the pointer. A line snaps to the nearest point; a bar, cell or slice is its own target. The box shows the value first and the time below it (`ChartTip`). Lines and cells also work with the keyboard. **Pickers** use `OptionPicker` (`shared/ui`); `floating` puts the list above a box that scrolls.
- **Usage dashboard (`UsageView`):** 4-tab view (`Overview`, `Requests`, `Errors`, `Quota`) with period (from **Last 24 hours** to 30 days), provider and project filters, KPI sparkline cards, activity heatmap, model health strips, model/project/ticket breakdowns, recent turn/error logs, and subscription quota cards with on-demand refresh.
- **Session statistics popover (`SessionStatsTrigger`):** Opens on **Context**: used percent, `used / limit` (the limit is **Auto-compact at** when set, otherwise the context window), a bar, the **Auto-compact at** list with a one-line hint, and one row per part the CLI reported plus free space. Pointing at a part of the bar shows its size and marks its row, and the other way round. It needs no scrollbar in this state. Speed, throughput, cache, cost and subagents sit under **More statistics**. A value that was not reported has no row, never a dash. Terminals show the same popover without **Auto-compact at**.
- **Settings hygiene:** Raw JSON configuration editors (`ProjectJsonEditor`) stay tucked behind an explicit `"Edit JSON"` toggle so forms remain clean and scannable; project permissions live strictly under **Settings → AI agent → Tools & permissions**.
- **Ticket Setup:** Starting a ticket always opens one dialog (Worktree or Local branch, branch, and collapsed **Agent & options**), filled with the project's defaults. A configured ticket returning from Backlog reuses its workspace after validation. **Agent & options** has one section for Implementation and one for Code Review, each with **Single** or **Multi**. Single shows provider, model and reasoning in one row. Multi shows the Lead and the workers: **Auto** has only the maximum, **Manual** a list with **Add** and ×. Switching between them keeps what was entered. The chat input changes the model of a ticket (`ModelEffortPopover`), and a pending model shows next to the current one.

### Workflow and terminal recovery

- In an idle workflow, show **Run Explain**, **Run Plan**, **Run Implement**, **Run tests**, **Run Code Review**, or **Move to Plan** as appropriate. Explain unmet prerequisites beside disabled actions.
- **Keep running** moves the terminal to **Sessions → Running in background**. **Show**, double-clicking the card, the floating `N terminals running` pill, and **Go to open terminal** restore that same tab. Active conversations offer **Open**.
- Display **Your turn** while waiting for the first transcript activity. Use **Working** only when a turn is active.

## Components and patterns

- **Shared primitives (`frontend/src/shared/ui/`):**
  - `Button`: `primary`, `secondary`, `ghost`, and `icon` variants (`36px` height, control radius); icon-only buttons require `aria-label` and `title`.
  - `Chip`: pill badge combining a status-colored Lucide icon with ink-colored text.
  - `Field`: persistent visible label with inline error message directly below the control.
  - `Tabs` / `TabPanel`: at most five tabs (`MaxFiveTabs`), active tab indicated with a `2px` `--primary` underline.
  - `Card` (`CardHeader`, `CardTitle`), `Disclosure` (collapsible Advanced sections), `CommandPalette`, `FullAccessConfirmDialog`, `Markdown`, `AnsiText`, `QuotaMeter`, and `ResizeHandle`.
- **Board columns:** each header has a light tint of its step color, with a matching icon and a count. Explain is blue, Plan violet, Implement teal, Code Review amber, Testing and Done green, Backlog neutral.
- **Board ticket cards:**
  1. Monospace issue key, issue type icon, and priority icon (High / Highest / Blocker / Critical only).
  2. Title (`text-ui` semibold, clamped to 2 lines).
  3. One status: a colored dot with a short text on a light tint (on Done cards, the Git delivery state). Never agent output or error messages. Those are in the ticket and the tooltip.
  4. The agent and model, then the share of the context window in use when it is known.
  - Selected cards use a `1.5px` `--primary` border and a light accent tint. Branch, AC count, Jira status, test/review status, version, and timestamps remain accessible via `aria-label`, the hover tooltip, and the ticket workspace Info drawer.
- **Icons and status:** Use **Lucide** icons only (no emoji). Status is always conveyed with icon + text, never color alone: Running (`Loader2` with spin), Waiting (`Hourglass`), Blocked (`AlertTriangle`), Needs you (`Hand`), Interrupted (`PauseCircle`), Passed/Approved (`CheckCircle2`), Failed/Rejected (`XCircle`), Delivery (`CircleDot` / `GitCommitHorizontal` / `CloudUpload`). Board cards use a dot in the status color next to the text instead of the icon.

## Accessibility and keyboard interaction

- **Keyboard shortcuts:**
  - `J` / `K`: move focus between board cards in reading order.
  - `Enter` on a focused card: open the ticket workspace (or Ticket Setup Modal for an unconfigured Backlog ticket).
  - `Ctrl+K`: open the command palette (reaches all views, Settings sections, themes, and tickets).
  - `Ctrl+Shift+B` / `Ctrl+Shift+C` / `Ctrl+Shift+I` (inside Ticket Workspace, ignored in inputs & `.xterm`): toggle Workspaces left sidebar, main pane, and Right sidebar.
  - `Ctrl+Shift+F`: open and focus the search bar in the active terminal (`Enter` / `Shift+Enter` navigate matches; `Esc` closes search and returns focus to the terminal).
  - `Alt+1`–`Alt+9`: focus a dock tab by index (`1` = Activity, `2` = Logs, `3`–`9` = terminal tabs).
  - ``Alt+` ``: toggle terminal dock collapse/expand.
  - `Esc`: close dialogs, popovers, menus, and the Ticket Workspace overlay, returning focus to the trigger.
- **Drag-and-drop alternative (WCAG 2.5.7):** Every board card provides a keyboard-accessible `"Move to…"` menu alongside pointer drag-and-drop.
- **Live announcements:** Real-time status updates announce through a contextual `role="status"` region rather than turning every badge into a live region.
- **Focus visibility:** `:focus-visible` renders a `2px` `--ring` outline with `2px` offset globally and is never suppressed.
