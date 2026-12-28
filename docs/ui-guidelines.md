# UI and UX Guidelines

KanbanShift uses shared tokens across its developer workspace ([D3](decisions.md#d3-uiux-and-visual-identity), [D19](decisions.md#d19-apache-20-license-and-clean-room-development)): Violet highlights app actions and selected rows. Workflow steps have their own colors, and running tickets show a small progress line. Dark is the default. Light and System are one click away in the status bar and saved under `localStorage['kanbanshift.theme.v2']`.

## Design tokens

All theme tokens live in [`frontend/src/styles/index.css`](../frontend/src/styles/index.css) and are automatically verified for WCAG 2.x contrast in [`frontend/src/styles/contrast.test.ts`](../frontend/src/styles/contrast.test.ts).

| Token | Light (`:root`) | Dark (`.dark`, default) | Usage |
| --- | --- | --- | --- |
| `--background` | `#FAF9FD` | `#0C0D12` | App canvas and chat |
| `--surface` | `#F2F0F8` | `#101117` | Sidebars, board columns, status bar |
| `--card` | `#FFFFFF` | `#171922` | Cards, message box, popovers |
| `--muted` | `#EBE7F4` | `#212431` | Active rows, hover and quiet fills |
| `--tabbar` / `--tab-active` | `#F2F0F8` / `#FFFFFF` | `#101117` / `#1E1D2C` | The bar of tabs above a pane |
| `--border` | `#DDD7E9` | `#292C38` | Hairline dividers and card edges |
| `--field` / `--input` | `#CEC5DC` / `#79698D` | `#393D4E` / `#747C93` | Edge of a text field at rest / under the pointer (≥ 3:1) |
| `--foreground` | `#211B30` | `#F3F4F6` | Primary text and headings |
| `--text-normal` | `#352B45` | `#D7DAE4` | Body text and Markdown |
| `--muted-foreground` | `#645A74` | `#9CA3AF` | Labels, metadata, placeholders |
| `--subtle-foreground` | `#766C86` | `#838B9D` | Icons or non-essential text only |
| `--primary` / `--primary-foreground` | `#6D3ECC` / `#FFFFFF` | `#8B5CF6` / `#0C0D12` | The main button and what is on it |
| `--ring` | `#8052DA` | `#A78BFA` | Keyboard focus ring |
| `--link` | `#245CB4` | `#60A5FA` | Links |
| `--status-success` | `#1C7541` | `#34D399` | Passed, approved, pushed |
| `--status-danger` | `#BF2C2C` | `#F87171` | Failed, blocked, rejected |
| `--status-warning` | `#95570A` | `#FBBF24` | Waits for the user, interrupted, uncommitted |
| `--status-running` | `#176E82` | `#67D8ED` | An agent or a check runs |
| `--column-explain` / `--column-plan` | `#365FA8` / `#234DA0` | `#85A7ED` / `#60A5FA` | Icons of the Explain and Plan columns |
| `--tint-blue` / `--tint-violet` / `--tint-amber` / `--tint-teal` / `--tint-green` | `#E5EEFC` / `#EEE7FB` / `#FDF2DD` / `#DFF4F6` / `#E1F6E8` | `#1B2C48` / `#281F40` / `#382C17` / `#15313B` / `#15372F` | Status of a card |
| `--diff-add-bg` / `--diff-add-word` | `#DDF3D8` / `#A9DB9B` | `#20361D` / `#2D4D28` | Added lines and changed words |
| `--diff-del-bg` / `--diff-del-word` | `#FFDEDE` / `#FFBABA` | `#4B1C1C` / `#7A2C2C` | Removed lines and changed words |

`@pierre/diffs` draws every diff. Its look is set in two places: the backgrounds, font and line height in `.diff-code` (`index.css`), and the code colors in `features/git/diffTheme.ts`, as in Visual Studio. The library needs plain values there, so they are not tokens. `contrast.test.ts` checks each of them on every diff background. The build keeps only the languages in `diffLanguages.ts`; other files show as plain text.

### Contrast requirements

Automated Vitest checks (`contrast.test.ts`) enforce both light and dark themes:
- **Text:** ≥ 4.5:1 for `--foreground` and `--muted-foreground` on `--background`, `--surface`, `--card`, and `--muted`, and for `--primary-foreground` on `--primary`.
- **Non-text UI:** ≥ 3.0:1 for form control borders (`--input`), focus rings (`--ring`), and status icons (`--status-*`).
- Form inputs, selects, and textareas apply `border-color: var(--input)` unlayered so control boundaries always meet WCAG 1.4.11.

## Typography, radii, shadows, and motion

- **Fonts (self-hosted via Vite bundle, no CDN):**
  - Body, UI, and headings (`--font-sans` and `--font-serif`): **Inter** (`@fontsource/inter`), headings with `-0.015em` letter-spacing.
  - Code, keys, branches, paths, diffs (`--font-mono`): **Geist Mono** (`@fontsource-variable/geist-mono`).
  - Six text sizes, defined in `index.css`. `typeScale.test.ts` rejects any other size:

    | Class | Size / line | Use |
    | --- | --- | --- |
    | `text-meta` | 12 / 16 | Times, labels, hints |
    | `text-ui` | 13 / 18 | Buttons, menus, lists |
    | `text-body` | 14 / 22 | Chat, plan, ticket text |
    | `text-title` | 16 / 22 | Pane and dialog titles |
    | `text-heading` | 24 / 32 | Page and plan titles |
    | `text-code` | 12 / 18 | Code, diffs, branches |

  - Reading text is at most about `760px` wide.
  - Section labels use semibold `text-meta` in `--muted-foreground` rather than wide-tracked uppercase.
- **Radii:**
  - Controls and icon buttons (`--radius-control`, `rounded-md`): `8px`
  - Cards and sub-panels (`--radius-card`, `rounded-lg`): `10px`
  - Inputs (`--radius-input`): `8px`
  - Pills and badges (`--radius-pill`, `--radius-badge`): `9999px`
  - Dialogs (`--radius-dialog`): `12px`
- **Shadows:**
  - Resting card (`--shadow-card`): `1px` `--border` + `0 1px 2px rgb(0 0 0 / 0.04)`
  - Dragged card (`--shadow-card-drag`): `0 8px 24px rgb(0 0 0 / 0.10)`
  - Chat composer (`--shadow-composer`): `0 2px 14px rgb(0 0 0 / 0.07)`
- **Motion:** Transitions stay within `150–200ms ease-out` with no decorative animation libraries. `@media (prefers-reduced-motion: reduce)` collapses animation and transition durations globally.

## Layout and navigation

- **Primary navigation (6 destinations, `shellNavigation.ts`):** **Chat**, **Jira**, **Board**, and **Agents** (`TOP_NAV`), with **Usage** and **Settings** pinned below (`BOTTOM_NAV`). **Chat** is the default view (`DEFAULT_VIEW = 'chat'`). **Memory** is contextual / deep-link-only (accessible from the **Chat** top bar, `Ctrl+K` command palette, or `#/memory` / `?view=memory`). Unrecognized deep-link targets fall back to **Chat**.
- **Collapsed icon rail (`IconRail.tsx`, `--layout-rail: 48px`):** the brand mark above and the same six primary destinations inside `nav[aria-label="Main"]`. Icons only, with tooltips and yellow attention counts on **Board** and **Agents**.
- **Expanded sidebar (`Sidebar.tsx`, `--layout-sidebar: 244px`):** project selector header, the four top primary destinations above the ticket list (grouped as **Needs you**, **In progress**, **Backlog** and **Done**), and **Usage** / **Settings** pinned below.
- **Top bar (`TopBar.tsx`, `38px`):** reopen-sidebar button when collapsed, active view and project name, contextual **Memory** button on **Chat**, and the `Ctrl+K` command palette trigger.
- **Chat landing (`ChatLanding.tsx`):** hosts the single-agent `ProjectChat` (with `DictationControl` in the composer slot) for the active project, or an **Open folder** empty state with no Jira requirement when no project is selected.
- **Status bar (`StatusBar.tsx`, `--layout-statusbar: 28px`):** connection, used quota per agent, **Update available**, theme and sign out. Telemetry such as memory and queue length is under **Settings → Diagnostics**.
- **Language:** English and Vietnamese are supported via `LanguagePicker.tsx` (first-run on macOS when `initialLanguage.ask === true`) and **Settings → General** (`GeneralSettings.tsx`).
- **Chat-first preference:** Offered during onboarding (`Onboarding.tsx`) and in **Settings → General** (`GeneralSettings.tsx`). Persisted as `chatFirst` in `kanbanshift.workspaceLayout.v2` (`workspaceLayoutStore.ts`), it closes the right sidebar, opens new tickets with the main pane hidden, defaults Start Ticket `defaultOpenTerminal` to `!chatFirst`, leaves explicit terminal launches available, and keeps previously saved pane trees (`kanbanshift.workspacePanes.v1`).
- **Panes:** a ticket has a tree of panes with tabs for chat, plan, changes, verification, ticket, terminal and files. Tabs move and split, and each ticket keeps its layout. A `40px` right `ToolRail` (`ToolRail.tsx`) toggles Chat, Ticket, Plan, Files and Git, Changes, Terminal, Tests and evidence, and Agent team.
- **Board toolbar:** Contains `Board · Changes` tabs (with modified file count badge on `Changes`), Jira import/connect actions, and the `Filter` button. Global search lives in the `Ctrl+K` command palette, and model/effort controls live inside the Ticket Workspace composer and terminal info strip.
- **Clean Board view:** Displays the workflow columns (`--layout-column: 280px`) without column overflow menus or an expanded bottom terminal dock. A single click previews the ticket on the right without changing the saved panel preference. When background PTYs are active while on the Board, a slim floating `N terminals running` pill (`data-testid="running-terminals-pill"`) lets you jump straight back into the active ticket workspace.
- **Focused 4-Zone Ticket Workspace (`TicketWorkspaceOverlay`):** Double-clicking a ticket card opens a full-viewport (`fixed inset-0`) workspace (`role="dialog"`):
  - **Zone 0 — Slim `38px` `WorkspaceNavbar`:** `← Board`, issue key & title, status chip (**Needs you** wins over the step), centered copyable branch label, contextual Diff controls (`Split | Unified`, `Collapse/Expand All`) when Changes is active, 4 pane toggles (`Workspaces sidebar | Chat | Main pane | Right sidebar`), and `⋯` overflow menu (`Open in CLI`, demoted `Custom launch…`, Refresh Jira, Move back to…, Remove worktree/ticket).
  - **Zone 1 — the sidebar of the app**, unchanged.
  - **Zone 2 — Center-Left Claude Chat (`TicketChatPane`):**
    - `ChatStream`: pure `--background` canvas with hybrid virtualization, borderless Markdown assistant prose, right-aligned `--muted` user bubbles, one quiet line for everything the agent did between two messages (*Edited app.ts, ran 7 commands +12 −3*) that opens the single calls and thoughts, a single authoritative `LiveStepStream`, queued follow-up cancellation banner, one row per finished step and per request to the workflow, and `ChangedFilesCard` at the end: the files that differ in Git right now with their line counts. It updates while the agent works, and a file opens in **Changes**.
    - `ChatDock`: stays above the composer and never scrolls. Shows permission requests, the running step with **Stop**, *Plan is ready for review* with **Open Plan**, *Explain is ready* as one line with **Open Plan**, and every blocked step with its reason and at least one way out.
    - `ChatComposer`: one rounded card with an auto-growing textarea, the `+` menu (Insert ticket brief, Continue terminal in chat, Intent modes: Ask / Change code / Change scope), `ModelEffortPopover`, `PermissionModePopover`, `SessionStatsTrigger` and a square send button with an arrow that also works while a turn or step runs. A quiet row below it has the changed files and `Open in CLI`.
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
- **Board columns:** a quiet header with an icon in the color of the step and a count. Explain is blue, Plan violet, Implement teal, Code Review amber, Testing and Done green, Backlog neutral.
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
