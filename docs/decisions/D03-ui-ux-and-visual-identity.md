# D3. UI/UX and visual identity

[Back to the decision index](../decisions.md)

**Colors.** Violet identifies KanbanShift actions and selected navigation. Blue marks Planning, violet Implementation, amber Testing, cyan Code Review, and emerald Done. Running tickets show their position in the workflow and a pulsing status light. Reduced-motion settings stop the pulse. Dark is the default. Light and System are one click away in the status bar and are kept in `localStorage['kanbanshift.theme.v2']`. All values are tokens in `index.css`, and `contrast.test.ts` checks them. A status is always an icon and text. The app icon is the violet KanbanShift mark and does not change with the theme.

**Type.** Self-hosted Inter, and Geist Mono for code, branches, paths and terminals, in six sizes only (`typeScale.test.ts`). Lucide icons.

**Frame.**
- A `48px` rail: Board, Agents, Jira, Memory, Usage, Settings.
- A sidebar with the project, search (`Ctrl+K`) and every ticket, grouped as Needs you, In progress, Backlog and Done.
- A status bar: connection, limits of the subscriptions, running agents, an update when there is one, theme and sign-out.

**Board.** Seven columns with a color and one short status per card. A click previews a ticket in the right panel, a double-click opens its workspace.

**Start Ticket.** Implementation and read-only Code Review have separate cards, side by side when there is room. The form body scrolls between the dialog title and its actions.

**Workspace of a ticket.** A header with title, status, branch and agents. Below it panes with tabs: Chat, Plan, Changes, Verification, Ticket, Terminal, Pull request, and one tab per open file or diff. Panes can be split, resized and closed, and each ticket remembers its layout. On the right are Git and Files. A new step opens its tab; a tab that the user picked stays until the next step.

- The plan and reviews are artifacts with their own tab, never only a part of the chat.
- What waits for the user, such as an approval, a question or a blocked step, stays above the message box and never scrolls away.
- Each stretch of agent work is one line that opens every call.
- **Agents** in the rail lists what waits for the user and what the agents did, for all tickets. The desktop app also shows system notifications.

**Files** open in Monaco, loaded on demand and with the style nonce of the page (D12). When a file changes on disk, an unchanged editor loads it again, and an edited one asks: Compare, Reload or Keep mine. Lists of many diffs use `@pierre/diffs`.

**Shortcuts** are ignored inside inputs and terminals, except those of the terminal itself.
