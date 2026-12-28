# D3. UI/UX and visual identity

[Back to the decision index](../decisions.md)

**Colors.** Violet identifies KanbanShift actions and selected navigation. Blue marks Planning, violet Implementation, amber Testing, cyan Code Review, and emerald Done. Running tickets show their position in the workflow and a pulsing status light. Reduced-motion settings stop the pulse. Dark is the default. Light and System are one click away in the status bar and are kept in `localStorage['kanbanshift.theme.v2']`. All values are tokens in `index.css`, and `contrast.test.ts` checks them. A status is always an icon and text. The app icon is the violet KanbanShift mark and does not change with the theme.

**Type.** Self-hosted Inter, and Geist Mono for code, branches, paths and terminals, in six sizes only (`typeScale.test.ts`). Lucide icons.

**Frame.**
- Six primary destinations (`frontend/src/app/shellNavigation.ts`): **Chat**, **Jira**, **Board**, and **Agents** (`TOP_NAV`), with **Usage** and **Settings** pinned below (`BOTTOM_NAV`). ArrowUp/ArrowDown/Home/End move focus across primary navigation buttons (`handlePrimaryNavKeyDown`).
- **Chat-first default.** Fresh opens land on **Chat** (`DEFAULT_VIEW = 'chat'`), hosting the single-agent `ProjectChat` in `frontend/src/app/ChatLanding.tsx` (with `DictationControl` in the composer slot). When no project is selected, Chat shows an **Open folder** empty state with no Jira requirement. Unrecognized deep-link views or settings sections fall back to **Chat** (`resolveDeepLink`, `resolveInitialView`).
- **Memory** (`MEMORY_NAV`) is a contextual / deep-link-only destination—not one of the six primary sidebar items—opened from the **Chat** top bar (`frontend/src/app/TopBar.tsx`), the `Ctrl+K` command palette, or `#/memory` / `?view=memory`.
- **Expanded sidebar** (`frontend/src/app/Sidebar.tsx`, `--layout-sidebar: 244px`): project selector header, the four top primary destinations above the ticket list (grouped as Needs you, In progress, Backlog and Done), and **Usage** / **Settings** pinned below.
- **Collapsed icon rail** (`frontend/src/app/IconRail.tsx`, `--layout-rail: 48px`): brand mark above and the same six primary destinations inside `nav[aria-label="Main"]`.
- **Top bar** (`frontend/src/app/TopBar.tsx`, `38px`): reopen-sidebar button when collapsed, active view and project name, contextual **Memory** action on **Chat**, and the `Ctrl+K` command palette trigger.
- **Status bar** (`frontend/src/app/StatusBar.tsx`, `--layout-statusbar: 28px`): connection, limits of the subscriptions, running agents, an update when there is one, theme and sign-out.
- **Language.** Desktop/app copy supports English (`en`) and Vietnamese (`vi`), chosen in `frontend/src/app/LanguagePicker.tsx` (first-run on macOS when `initialLanguage.ask === true`) or `frontend/src/features/settings/GeneralSettings.tsx` (see D41).

**Board.** Seven columns with a color and one short status per card. A click previews a ticket in the right panel, a double-click opens its workspace.

**Start Ticket.** Implementation and read-only Code Review have separate cards, side by side when there is room. The form body scrolls between the dialog title and its actions.

**Workspace of a ticket.** A header with title, status, branch and agents. Below it panes with tabs: Chat, Plan, Changes, Verification, Ticket, Terminal, Pull request, and one tab per open file or diff. Panes can be split, resized and closed, and each ticket remembers its layout. On the right are Git and Files. A new step opens its tab; a tab that the user picked stays until the next step.

- The plan and reviews are artifacts with their own tab, never only a part of the chat.
- What waits for the user, such as an approval, a question or a blocked step, stays above the message box and never scrolls away.
- Each stretch of agent work is one line that opens every call.
- **Agents** in the rail lists what waits for the user and what the agents did, for all tickets. The desktop app also shows system notifications.

**Files** open in Monaco, loaded on demand and with the style nonce of the page (D12). When a file changes on disk, an unchanged editor loads it again, and an edited one asks: Compare, Reload or Keep mine. Lists of many diffs use `@pierre/diffs`.

**Shortcuts** are ignored inside inputs and terminals, except those of the terminal itself.

**Ticket right rail and chat-first workspace preference.** Inside the ticket workspace (`frontend/src/app/TicketWorkspaceOverlay.tsx`), the `40px` `ToolRail` (`frontend/src/features/workspace/ToolRail.tsx`) toggles Chat, Ticket, Plan, Files and Git, Changes, Terminal, Tests and evidence, and Agent team. The `chatFirst` preference (`frontend/src/features/workspace/workspaceLayoutStore.ts`, persisted in `kanbanshift.workspaceLayout.v2`) is offered during onboarding (`frontend/src/features/onboarding/Onboarding.tsx`) and in **Settings → General** (`frontend/src/features/settings/GeneralSettings.tsx`). It closes the right sidebar, opens new tickets with the main pane hidden (`mainHidden: true`), defaults Start Ticket `defaultOpenTerminal` to `!chatFirst`, leaves explicit terminal launches available, and retains previously saved per-ticket pane trees (`kanbanshift.workspacePanes.v1`).
