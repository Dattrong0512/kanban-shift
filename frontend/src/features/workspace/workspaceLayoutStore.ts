import { useCallback } from 'react'
import { createStore, shallowEqual, useStore } from '../../lib/store'

export type RightMainMode = 'changes' | 'terminal' | 'logs' | null
export type DiffViewMode = 'split' | 'unified'
export type RightSectionKey = 'changes' | 'git' | 'terminal' | 'ticket'

export interface TicketWorkspaceLayout {
  rightMainMode: RightMainMode
  isChatVisible: boolean
  terminalPromoted: boolean
}

export interface WorkspaceLayoutState {
  leftSidebarOpen: boolean
  rightSidebarOpen: boolean
  chatSplitPercent: number
  diffViewMode: DiffViewMode
  allDiffsCollapsed: boolean
  rightSectionsExpanded: Record<RightSectionKey, boolean>
  byTicket: Record<string, TicketWorkspaceLayout>
}

export const WORKSPACE_LAYOUT_STORAGE_KEY = 'kanbanshift.workspaceLayout.v1'
export const DEFAULT_CHAT_SPLIT_PERCENT = 50
export const MIN_CHAT_SPLIT_PERCENT = 28
export const MAX_CHAT_SPLIT_PERCENT = 72
export const LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH = 1600
export const RIGHT_SIDEBAR_DEFAULT_OPEN_WIDTH = 1180

export const DEFAULT_RIGHT_SECTIONS: Record<RightSectionKey, boolean> = Object.freeze({
  changes: true,
  git: true,
  terminal: false,
  ticket: false,
})

export const DEFAULT_TICKET_LAYOUT: TicketWorkspaceLayout = Object.freeze({
  rightMainMode: 'changes',
  isChatVisible: true,
  terminalPromoted: false,
})

interface PersistedWorkspaceLayout {
  leftSidebarOpen?: boolean
  rightSidebarOpen?: boolean
  chatSplitPercent?: number
  diffViewMode?: DiffViewMode
  rightSectionsExpanded?: Partial<Record<RightSectionKey, boolean>>
}

function viewportWidth(): number {
  if (typeof window === 'undefined' || typeof window.innerWidth !== 'number' || window.innerWidth <= 0) {
    return 1440
  }

  return window.innerWidth
}

function clampSplitPercent(value: number): number {
  if (!Number.isFinite(value)) {
    return DEFAULT_CHAT_SPLIT_PERCENT
  }

  return Math.max(MIN_CHAT_SPLIT_PERCENT, Math.min(MAX_CHAT_SPLIT_PERCENT, Math.round(value)))
}

function computeInitialState(): WorkspaceLayoutState {
  const width = viewportWidth()
  const defaultLeftOpen = width > LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH
  const defaultRightOpen = width >= RIGHT_SIDEBAR_DEFAULT_OPEN_WIDTH

  let persisted: PersistedWorkspaceLayout | null = null

  try {
    const raw = localStorage.getItem(WORKSPACE_LAYOUT_STORAGE_KEY)

    if (raw) {
      const parsed = JSON.parse(raw) as unknown

      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        persisted = parsed as PersistedWorkspaceLayout
      }
    }
  } catch {
    persisted = null
  }

  const persistedSections = persisted?.rightSectionsExpanded
  const rightSectionsExpanded: Record<RightSectionKey, boolean> = {
    changes: typeof persistedSections?.changes === 'boolean' ? persistedSections.changes : DEFAULT_RIGHT_SECTIONS.changes,
    git: typeof persistedSections?.git === 'boolean' ? persistedSections.git : DEFAULT_RIGHT_SECTIONS.git,
    terminal: typeof persistedSections?.terminal === 'boolean' ? persistedSections.terminal : DEFAULT_RIGHT_SECTIONS.terminal,
    ticket: typeof persistedSections?.ticket === 'boolean' ? persistedSections.ticket : DEFAULT_RIGHT_SECTIONS.ticket,
  }

  // On <= 1600px viewports, keep the left sidebar auto-collapsed while the default right-main Changes pane is open.
  const leftSidebarOpen =
    width <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH
      ? false
      : typeof persisted?.leftSidebarOpen === 'boolean'
        ? persisted.leftSidebarOpen
        : defaultLeftOpen

  const rightSidebarOpen =
    typeof persisted?.rightSidebarOpen === 'boolean' ? persisted.rightSidebarOpen : defaultRightOpen

  const chatSplitPercent =
    typeof persisted?.chatSplitPercent === 'number'
      ? clampSplitPercent(persisted.chatSplitPercent)
      : DEFAULT_CHAT_SPLIT_PERCENT

  const diffViewMode: DiffViewMode =
    persisted?.diffViewMode === 'unified' || persisted?.diffViewMode === 'split'
      ? persisted.diffViewMode
      : 'split'

  return {
    leftSidebarOpen,
    rightSidebarOpen,
    chatSplitPercent,
    diffViewMode,
    allDiffsCollapsed: false,
    rightSectionsExpanded,
    byTicket: {},
  }
}

function persistGlobalState(state: WorkspaceLayoutState): void {
  try {
    const payload: PersistedWorkspaceLayout = {
      leftSidebarOpen: state.leftSidebarOpen,
      rightSidebarOpen: state.rightSidebarOpen,
      chatSplitPercent: state.chatSplitPercent,
      diffViewMode: state.diffViewMode,
      rightSectionsExpanded: state.rightSectionsExpanded,
    }
    localStorage.setItem(WORKSPACE_LAYOUT_STORAGE_KEY, JSON.stringify(payload))
  } catch {
    // Storage unavailable.
  }
}

const layoutStore = createStore<WorkspaceLayoutState>(computeInitialState())

function updateLayout(updater: (prev: WorkspaceLayoutState) => WorkspaceLayoutState): void {
  layoutStore.setState((prev) => {
    const next = updater(prev)

    if (!Object.is(next, prev)) {
      persistGlobalState(next)
    }

    return next
  })
}

export function getTicketLayout(state: WorkspaceLayoutState, ticketId: string | null): TicketWorkspaceLayout {
  if (!ticketId) {
    return DEFAULT_TICKET_LAYOUT
  }

  return state.byTicket[ticketId] ?? DEFAULT_TICKET_LAYOUT
}

export function getWorkspaceLayoutState(): WorkspaceLayoutState {
  return layoutStore.getState()
}

export function resetWorkspaceLayoutForTests(): void {
  try {
    localStorage.removeItem(WORKSPACE_LAYOUT_STORAGE_KEY)
  } catch {
    // Ignore storage failures in test teardown.
  }

  layoutStore.setState(computeInitialState())
}

export function setLeftSidebarOpen(open: boolean): void {
  updateLayout((prev) => {
    if (prev.leftSidebarOpen === open) {
      return prev
    }

    return {
      ...prev,
      leftSidebarOpen: open,
    }
  })
}

export function toggleLeftSidebar(): void {
  updateLayout((prev) => ({
    ...prev,
    leftSidebarOpen: !prev.leftSidebarOpen,
  }))
}

export function setRightSidebarOpen(open: boolean): void {
  updateLayout((prev) => {
    if (prev.rightSidebarOpen === open) {
      return prev
    }

    return {
      ...prev,
      rightSidebarOpen: open,
    }
  })
}

export function toggleRightSidebar(): void {
  updateLayout((prev) => ({
    ...prev,
    rightSidebarOpen: !prev.rightSidebarOpen,
  }))
}

export function setChatSplitPercent(percent: number): void {
  const clamped = clampSplitPercent(percent)
  updateLayout((prev) => {
    if (prev.chatSplitPercent === clamped) {
      return prev
    }

    return {
      ...prev,
      chatSplitPercent: clamped,
    }
  })
}

export function toggleRightSection(section: RightSectionKey): void {
  updateLayout((prev) => ({
    ...prev,
    rightSectionsExpanded: {
      ...prev.rightSectionsExpanded,
      [section]: !prev.rightSectionsExpanded[section],
    },
  }))
}

export function setRightSectionExpanded(section: RightSectionKey, expanded: boolean): void {
  updateLayout((prev) => {
    if (prev.rightSectionsExpanded[section] === expanded) {
      return prev
    }

    return {
      ...prev,
      rightSectionsExpanded: {
        ...prev.rightSectionsExpanded,
        [section]: expanded,
      },
    }
  })
}

export function setDiffViewMode(mode: DiffViewMode): void {
  updateLayout((prev) => {
    if (prev.diffViewMode === mode) {
      return prev
    }

    return {
      ...prev,
      diffViewMode: mode,
    }
  })
}

export function toggleAllDiffsCollapsed(): void {
  updateLayout((prev) => ({
    ...prev,
    allDiffsCollapsed: !prev.allDiffsCollapsed,
  }))
}

export function setRightMainMode(ticketId: string, mode: RightMainMode): void {
  updateLayout((prev) => {
    const current = getTicketLayout(prev, ticketId)
    const nextTerminalPromoted = mode === 'terminal' ? current.terminalPromoted : false
    const nextChatVisible = mode === null ? true : current.isChatVisible
    const shouldAutoCollapseLeft = mode !== null && viewportWidth() <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH

    return {
      ...prev,
      leftSidebarOpen: shouldAutoCollapseLeft ? false : prev.leftSidebarOpen,
      byTicket: {
        ...prev.byTicket,
        [ticketId]: {
          rightMainMode: mode,
          isChatVisible: nextChatVisible,
          terminalPromoted: nextTerminalPromoted,
        },
      },
    }
  })
}

export function toggleRightMainChanges(ticketId: string): void {
  const current = getTicketLayout(layoutStore.getState(), ticketId)
  setRightMainMode(ticketId, current.rightMainMode === 'changes' ? null : 'changes')
}

export function toggleChatVisible(ticketId: string): void {
  updateLayout((prev) => {
    const current = getTicketLayout(prev, ticketId)
    const nextVisible = !current.isChatVisible

    // Never hide both Chat and Right-Main simultaneously: keep Changes visible when hiding Chat.
    const nextRightMode = !nextVisible && current.rightMainMode === null ? 'changes' : current.rightMainMode

    return {
      ...prev,
      byTicket: {
        ...prev.byTicket,
        [ticketId]: {
          ...current,
          isChatVisible: nextVisible,
          rightMainMode: nextRightMode,
        },
      },
    }
  })
}

/** Promotes the ticket terminal from Right Sidebar to Center-Right (Zone 3) without dropping the PTY. */
export function promoteTerminal(ticketId: string): void {
  updateLayout((prev) => {
    const current = getTicketLayout(prev, ticketId)
    const shouldAutoCollapseLeft = viewportWidth() <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH

    return {
      ...prev,
      leftSidebarOpen: shouldAutoCollapseLeft ? false : prev.leftSidebarOpen,
      byTicket: {
        ...prev.byTicket,
        [ticketId]: {
          ...current,
          rightMainMode: 'terminal',
          terminalPromoted: true,
        },
      },
    }
  })
}

/** Collapses a promoted terminal back to the Right Sidebar Terminal accordion without dropping the PTY. */
export function demoteTerminal(ticketId: string): void {
  updateLayout((prev) => {
    const current = getTicketLayout(prev, ticketId)

    return {
      ...prev,
      rightSidebarOpen: true,
      rightSectionsExpanded: {
        ...prev.rightSectionsExpanded,
        terminal: true,
      },
      byTicket: {
        ...prev.byTicket,
        [ticketId]: {
          ...current,
          rightMainMode: 'changes',
          terminalPromoted: false,
        },
      },
    }
  })
}

/** Applies responsive auto-collapse on viewport resize (<= 1600px collapses Left Sidebar when right-main is open). */
export function syncResponsiveWorkspaceLayout(ticketId: string | null): void {
  const width = viewportWidth()

  if (width > LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH) {
    return
  }

  const state = layoutStore.getState()
  const ticketLayout = getTicketLayout(state, ticketId)

  if (ticketLayout.rightMainMode !== null && state.leftSidebarOpen) {
    setLeftSidebarOpen(false)
  }
}

export function useLeftSidebarOpen(): boolean {
  return useStore(layoutStore, (s) => s.leftSidebarOpen)
}

export function useRightSidebarOpen(): boolean {
  return useStore(layoutStore, (s) => s.rightSidebarOpen)
}

export function useChatSplitPercent(): number {
  return useStore(layoutStore, (s) => s.chatSplitPercent)
}

export function useRightSectionsExpanded(): Record<RightSectionKey, boolean> {
  return useStore(layoutStore, (s) => s.rightSectionsExpanded, shallowEqual)
}

export function useDiffViewControls(): { diffViewMode: DiffViewMode; allDiffsCollapsed: boolean } {
  return useStore(
    layoutStore,
    (s) => ({ diffViewMode: s.diffViewMode, allDiffsCollapsed: s.allDiffsCollapsed }),
    shallowEqual,
  )
}

export function useTicketWorkspaceLayout(ticketId: string | null): TicketWorkspaceLayout {
  const select = useCallback(
    (s: WorkspaceLayoutState) => getTicketLayout(s, ticketId),
    [ticketId],
  )
  return useStore(layoutStore, select, shallowEqual)
}
