import { useCallback } from 'react'
import { createStore, shallowEqual, useStore } from '../../lib/store'
import type { Column } from '../workflow/workflowApi'

export type WorkspaceTab = 'plan' | 'changes' | 'terminal' | 'ticket'
/** The open tab of the main pane; null = the pane is hidden. */
export type RightMainMode = WorkspaceTab | null
export type DiffViewMode = 'split' | 'unified'
export type RightSectionKey = 'files' | 'git'

export interface TicketWorkspaceLayout {
  rightMainMode: RightMainMode
  isChatVisible: boolean
  /** The workflow step the tab was last matched to. */
  step: Column | null
  /** The tab whose change request box is open. */
  requestingChanges: WorkspaceTab | null
}

export interface WorkspaceLayoutState {
  leftSidebarOpen: boolean
  rightSidebarOpen: boolean
  rightSidebarWidth: number
  chatSplitPercent: number
  diffViewMode: DiffViewMode
  allDiffsCollapsed: boolean
  rightSectionsExpanded: Record<RightSectionKey, boolean>
  byTicket: Record<string, TicketWorkspaceLayout>
}

export const WORKSPACE_LAYOUT_STORAGE_KEY = 'kanbanshift.workspaceLayout.v2'
const PREVIOUS_STORAGE_KEY = 'kanbanshift.workspaceLayout.v1'
export const DEFAULT_CHAT_SPLIT_PERCENT = 50
export const MIN_CHAT_SPLIT_PERCENT = 28
export const MAX_CHAT_SPLIT_PERCENT = 72
export const LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH = 1600
export const RIGHT_SIDEBAR_DEFAULT_OPEN_WIDTH = 1180
export const RIGHT_SIDEBAR_WIDTH = { min: 240, max: 480, initial: 300 } as const

export const DEFAULT_RIGHT_SECTIONS: Record<RightSectionKey, boolean> = Object.freeze({
  files: true,
  git: true,
})

export const DEFAULT_TICKET_LAYOUT: TicketWorkspaceLayout = Object.freeze({
  rightMainMode: 'ticket',
  isChatVisible: true,
  step: null,
  requestingChanges: null,
})

interface PersistedWorkspaceLayout {
  leftSidebarOpen?: boolean
  rightSidebarOpen?: boolean
  rightSidebarWidth?: number
  chatSplitPercent?: number
  diffViewMode?: DiffViewMode
  /** v1 called the file list "changes". */
  rightSectionsExpanded?: Partial<Record<RightSectionKey | 'changes', boolean>>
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

function clampSidebarWidth(value: number): number {
  return Math.max(RIGHT_SIDEBAR_WIDTH.min, Math.min(RIGHT_SIDEBAR_WIDTH.max, Math.round(value)))
}

/** What the user looks at in each step: the ticket before a plan exists, then the plan, then the code. */
export function defaultTabFor(step: Column | null): WorkspaceTab {
  switch (step) {
    case 'plan':
    case 'planReview':
      return 'plan'
    case 'implement':
    case 'testing':
    case 'codeReview':
    case 'done':
      return 'changes'
    default:
      return 'ticket'
  }
}

function computeInitialState(): WorkspaceLayoutState {
  const width = viewportWidth()
  const defaultLeftOpen = width > LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH
  const defaultRightOpen = width >= RIGHT_SIDEBAR_DEFAULT_OPEN_WIDTH

  let persisted: PersistedWorkspaceLayout | null = null

  try {
    const raw = localStorage.getItem(WORKSPACE_LAYOUT_STORAGE_KEY) ?? localStorage.getItem(PREVIOUS_STORAGE_KEY)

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
  const filesExpanded = persistedSections?.files ?? persistedSections?.changes
  const rightSectionsExpanded: Record<RightSectionKey, boolean> = {
    files: typeof filesExpanded === 'boolean' ? filesExpanded : DEFAULT_RIGHT_SECTIONS.files,
    git: typeof persistedSections?.git === 'boolean' ? persistedSections.git : DEFAULT_RIGHT_SECTIONS.git,
  }

  // On <= 1600px viewports, keep the left sidebar auto-collapsed while the main pane is open.
  const leftSidebarOpen =
    width <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH
      ? false
      : typeof persisted?.leftSidebarOpen === 'boolean'
        ? persisted.leftSidebarOpen
        : defaultLeftOpen

  const rightSidebarOpen =
    typeof persisted?.rightSidebarOpen === 'boolean' ? persisted.rightSidebarOpen : defaultRightOpen

  const rightSidebarWidth =
    typeof persisted?.rightSidebarWidth === 'number' && Number.isFinite(persisted.rightSidebarWidth)
      ? clampSidebarWidth(persisted.rightSidebarWidth)
      : RIGHT_SIDEBAR_WIDTH.initial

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
    rightSidebarWidth,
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
      rightSidebarWidth: state.rightSidebarWidth,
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
    localStorage.removeItem(PREVIOUS_STORAGE_KEY)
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

export function setRightSidebarWidth(width: number): void {
  const clamped = clampSidebarWidth(width)
  updateLayout((prev) => (prev.rightSidebarWidth === clamped ? prev : { ...prev, rightSidebarWidth: clamped }))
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

function updateTicketLayout(
  ticketId: string,
  change: (current: TicketWorkspaceLayout) => TicketWorkspaceLayout,
  opensPane = false,
): void {
  updateLayout((prev) => {
    const current = getTicketLayout(prev, ticketId)
    const next = change(current)

    if (next === current) {
      return prev
    }

    const collapseLeft = opensPane && next.rightMainMode !== null && viewportWidth() <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH
    return {
      ...prev,
      leftSidebarOpen: collapseLeft ? false : prev.leftSidebarOpen,
      byTicket: { ...prev.byTicket, [ticketId]: next },
    }
  })
}

export function setRightMainMode(ticketId: string, mode: RightMainMode): void {
  updateTicketLayout(
    ticketId,
    (current) => ({
      ...current,
      rightMainMode: mode,
      // Never hide both panes.
      isChatVisible: mode === null ? true : current.isChatVisible,
    }),
    true,
  )
}

/**
 * Opens the tab that fits the step when the ticket moves on. A tab the user picked stays until then, a hidden pane stays
 * hidden, and an open terminal is never taken away.
 */
export function syncTicketStep(ticketId: string, step: Column): void {
  updateTicketLayout(ticketId, (current) => {
    if (current.step === step) {
      return current
    }

    const known = ticketId in layoutStore.getState().byTicket
    const next = { ...current, step, requestingChanges: null }

    if (known && (current.rightMainMode === null || current.rightMainMode === 'terminal')) {
      return next
    }

    if (current.step !== null && defaultTabFor(current.step) === defaultTabFor(step)) {
      return next
    }

    return { ...next, rightMainMode: known && current.step === null ? current.rightMainMode : defaultTabFor(step) }
  })
}

export function toggleRightMain(ticketId: string): void {
  const current = getTicketLayout(layoutStore.getState(), ticketId)
  setRightMainMode(ticketId, current.rightMainMode === null ? defaultTabFor(current.step) : null)
}

export function toggleRightMainChanges(ticketId: string): void {
  const current = getTicketLayout(layoutStore.getState(), ticketId)
  setRightMainMode(ticketId, current.rightMainMode === 'changes' ? null : 'changes')
}

export function setRequestingChanges(ticketId: string, tab: WorkspaceTab | null): void {
  updateTicketLayout(ticketId, (current) => (current.requestingChanges === tab ? current : { ...current, requestingChanges: tab }))
}

export function toggleChatVisible(ticketId: string): void {
  updateTicketLayout(ticketId, (current) => {
    const isChatVisible = !current.isChatVisible
    return {
      ...current,
      isChatVisible,
      rightMainMode: !isChatVisible && current.rightMainMode === null ? defaultTabFor(current.step) : current.rightMainMode,
    }
  })
}

/** Opens the Terminal tab. */
export function promoteTerminal(ticketId: string): void {
  setRightMainMode(ticketId, 'terminal')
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

export function useRightSidebarWidth(): number {
  return useStore(layoutStore, (s) => s.rightSidebarWidth)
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
