import { preloadable } from '../lib/preloadable'

export const BoardScreen = preloadable(() => import('./BoardWorkspace').then((m) => ({ default: m.BoardWorkspace })))
export const DockScreen = preloadable(() => import('./DockContainer').then((m) => ({ default: m.DockContainer })))

export const TicketWorkspaceScreen = preloadable(() =>
  import('./TicketWorkspaceOverlay').then((m) => ({ default: m.TicketWorkspaceOverlay })),
)
export const TicketChatScreen = preloadable(() =>
  import('../features/chat/TicketChatPane').then((m) => ({ default: m.TicketChatPane })),
)
export const TicketPanelScreen = preloadable(() =>
  import('../features/tickets/TicketPanel').then((m) => ({ default: m.TicketPanel })),
)
export const StartTicketScreen = preloadable(() =>
  import('../features/workflow/StartTicketModal').then((m) => ({ default: m.StartTicketModal })),
)
export const SkipStepsScreen = preloadable(() =>
  import('../features/workflow/SkipStepsDialog').then((m) => ({ default: m.SkipStepsDialog })),
)
export const TerminalConflictScreen = preloadable(() =>
  import('../features/agents/TerminalConflictDialog').then((m) => ({ default: m.TerminalConflictDialog })),
)
export const ChangesScreen =preloadable(() =>
  import('../features/git/MultiFileDiffFeed').then((m) => ({ default: m.MultiFileDiffFeed })),
)
export const TestScreen = preloadable(() =>
  import('../features/testing/TestWorkspace').then((m) => ({ default: m.TestWorkspace })),
)

export const FileTab = preloadable(() => import('./FileTab').then((m) => ({ default: m.FileTab })))
export const PullRequestTab = preloadable(() => import('./PullRequestTab').then((m) => ({ default: m.PullRequestTab })))

/** Safari has no idle callback, so a short pause has to do there. */
function whenIdle(): Promise<void> {
  return new Promise((resolve) => {
    if (typeof window.requestIdleCallback === 'function') {
      window.requestIdleCallback(() => resolve(), { timeout: 2000 })
    } else {
      window.setTimeout(resolve, 50)
    }
  })
}

/** Fetches the code of the board and the ticket screens once the page is idle, so opening them never waits for it. */
export function preloadTicketScreens(): () => void {
  let stopped = false

  // One at a time, and only while the page has nothing else to do, so the first screen itself never waits for this.
  const preloadAll = async () => {
    for (const screen of [
      BoardScreen,
      DockScreen,
      TicketWorkspaceScreen,
      TicketChatScreen,
      ChangesScreen,
      TestScreen,
      TicketPanelScreen,
      StartTicketScreen,
      SkipStepsScreen,
      TerminalConflictScreen,
    ]) {
      await whenIdle()

      if (stopped) {
        return
      }

      await screen.preload()
    }
  }

  const handle = window.setTimeout(() => void preloadAll(), 1000)
  return () => {
    stopped = true
    window.clearTimeout(handle)
  }
}
