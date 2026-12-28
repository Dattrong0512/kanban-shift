import { useCallback } from 'react'
import { createStore, shallowEqual, useStore } from '../../lib/store'
import {
  builtinTab,
  defaultPanes,
  findTab,
  listGroups,
  mainGroup,
  moveTabToOtherPane,
  openTab,
  parsePanes,
  withoutTabs,
  WORKSPACE_TABS,
  type PaneNode,
  type PaneTab,
} from '../panes/paneTree'
import { normalizeColumn, type Column } from '../workflow/workflowApi'
import { defaultTabFor, type WorkspaceTab } from './workspaceTabs'

export { defaultTabFor, type WorkspaceTab } from './workspaceTabs'

/** The open tab of the main pane. `other` is a file or the pull request; null = the pane is hidden. */
export type RightMainMode = WorkspaceTab | 'other' | null
export type DiffViewMode = 'split' | 'unified'
export type RightSectionKey = 'files' | 'git'

export interface TicketWorkspaceLayout {
  panes: PaneNode
  /** Hidden tabs stay in `panes`, so they come back to the same place. */
  chatHidden: boolean
  mainHidden: boolean
  /** The workflow step the tab was last matched to. */
  step: Column | null
  /** The tab whose change request box is open. */
  requestingChanges: WorkspaceTab | null
}

export interface WorkspaceLayoutState {
  leftSidebarOpen: boolean
  rightSidebarOpen: boolean
  rightSidebarWidth: number
  diffViewMode: DiffViewMode
  allDiffsCollapsed: boolean
  rightSectionsExpanded: Record<RightSectionKey, boolean>
  chatFirst?: boolean
  byTicket: Record<string, TicketWorkspaceLayout>
}

export const WORKSPACE_LAYOUT_STORAGE_KEY = 'kanbanshift.workspaceLayout.v2'
const PREVIOUS_STORAGE_KEY = 'kanbanshift.workspaceLayout.v1'
export const WORKSPACE_PANES_STORAGE_KEY = 'kanbanshift.workspacePanes.v1'
const MAX_SAVED_TICKETS = 100
export const LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH = 1280
export const RIGHT_SIDEBAR_DEFAULT_OPEN_WIDTH = 1180
export const RIGHT_SIDEBAR_WIDTH = { min: 240, max: 480, initial: 300 } as const

export const DEFAULT_RIGHT_SECTIONS: Record<RightSectionKey, boolean> = Object.freeze({
  files: true,
  git: true,
})

export const DEFAULT_TICKET_LAYOUT: TicketWorkspaceLayout = Object.freeze({
  panes: defaultPanes(),
  chatHidden: false,
  mainHidden: false,
  step: null,
  requestingChanges: null,
})

interface PersistedWorkspaceLayout {
  chatFirst?: boolean
  leftSidebarOpen?: boolean
  rightSidebarOpen?: boolean
  rightSidebarWidth?: number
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

function clampSidebarWidth(value: number): number {
  return Math.max(RIGHT_SIDEBAR_WIDTH.min, Math.min(RIGHT_SIDEBAR_WIDTH.max, Math.round(value)))
}

function readSavedPanes(): Record<string, TicketWorkspaceLayout> {
  const byTicket: Record<string, TicketWorkspaceLayout> = {}

  try {
    const saved = JSON.parse(localStorage.getItem(WORKSPACE_PANES_STORAGE_KEY) ?? '{}') as Record<string, { panes?: unknown; step?: unknown; mainHidden?: unknown } | null>

    for (const [ticketId, value] of Object.entries(saved)) {
      const panes = parsePanes(value?.panes)

      if (panes) {
        byTicket[ticketId] = { ...DEFAULT_TICKET_LAYOUT, panes, mainHidden: value?.mainHidden === true && !!findTab(panes, 'chat'), step: typeof value?.step === 'string' ? normalizeColumn(value.step) : null }
      }
    }
  } catch {
    // The default layout is fine.
  }

  return byTicket
}

function savePanes(byTicket: Record<string, TicketWorkspaceLayout>): void {
  try {
    const newest = Object.entries(byTicket).slice(-MAX_SAVED_TICKETS)
    localStorage.setItem(WORKSPACE_PANES_STORAGE_KEY, JSON.stringify(Object.fromEntries(newest.map(([id, { panes, step, mainHidden }]) => [id, { panes, step, mainHidden }]))))
  } catch {
    // Storage unavailable.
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

  // On narrow windows, keep the left sidebar auto-collapsed while the main pane is open.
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

  const diffViewMode: DiffViewMode =
    persisted?.diffViewMode === 'unified' || persisted?.diffViewMode === 'split'
      ? persisted.diffViewMode
      : 'split'

  return {
    chatFirst: persisted?.chatFirst === true,
    leftSidebarOpen,
    rightSidebarOpen,
    rightSidebarWidth,
    diffViewMode,
    allDiffsCollapsed: false,
    rightSectionsExpanded,
    byTicket: readSavedPanes(),
  }
}

function persistGlobalState(state: WorkspaceLayoutState): void {
  try {
    const payload: PersistedWorkspaceLayout = {
      chatFirst: state.chatFirst,
      leftSidebarOpen: state.leftSidebarOpen,
      rightSidebarOpen: state.rightSidebarOpen,
      rightSidebarWidth: state.rightSidebarWidth,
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

      if (next.byTicket !== prev.byTicket) {
        savePanes(next.byTicket)
      }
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
    localStorage.removeItem(WORKSPACE_PANES_STORAGE_KEY)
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

export function setChatFirst(chatFirst: boolean): void {
  updateLayout((prev) => ({ ...prev, chatFirst, rightSidebarOpen: chatFirst ? false : prev.rightSidebarOpen }))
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

    const collapseLeft = opensPane && !next.mainHidden && viewportWidth() <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH
    // The newest comes last, so the oldest is the first one that is not saved.
    const others = { ...prev.byTicket }
    delete others[ticketId]
    return {
      ...prev,
      leftSidebarOpen: collapseLeft ? false : prev.leftSidebarOpen,
      byTicket: { ...others, [ticketId]: next },
    }
  })
}

/** The panes on the screen now. */
export function visiblePanes({ panes, chatHidden, mainHidden }: TicketWorkspaceLayout): PaneNode {
  const visible = withoutTabs(panes, (tab) => (tab.kind === 'chat' ? chatHidden : mainHidden))
  return visible ?? { type: 'group', id: 'left', tabs: [builtinTab('chat')], active: 'chat' }
}

export function isChatVisible(layout: TicketWorkspaceLayout): boolean {
  return !layout.chatHidden && findTab(layout.panes, 'chat')?.group.active === 'chat'
}

export function mainModeOf(layout: TicketWorkspaceLayout): RightMainMode {
  if (layout.mainHidden) {
    return null
  }

  const open = listGroups(layout.panes).map((group) => group.tabs.find((tab) => tab.id === group.active))
  const active = open.find((tab) => tab?.kind === 'changes') ?? activeMainTab(layout.panes)
  return active ? (WORKSPACE_TABS.find((tab) => tab === active.kind) ?? 'other') : null
}

/** In a pane with the chat and other tabs, the chat can be the active one. Then no main tab is open. */
function activeMainTab(panes: PaneNode): PaneTab | null {
  const group = mainGroup(panes)
  const active = group?.tabs.find((tab) => tab.id === group.active)
  return active && active.kind !== 'chat' ? active : null
}

/** Any change from the panes themselves: another tab, a split, a move, a new size. */
export function changePanes(ticketId: string, change: (panes: PaneNode) => PaneNode): void {
  updateTicketLayout(ticketId, (current) => {
    const panes = change(current.panes)

    if (panes === current.panes) {
      return current
    }

    if (findTab(panes, 'chat')) {
      return { ...current, panes }
    }

    // Closing the chat only hides it.
    const withChat: PaneNode = {
      type: 'split',
      id: 'chat-split',
      direction: 'row',
      sizes: [50, 50],
      children: [{ type: 'group', id: 'chat-group', tabs: [builtinTab('chat')], active: 'chat' }, panes],
    }
    return { ...current, panes: withChat, chatHidden: true }
  })
}

export function openPaneTab(ticketId: string, tab: PaneTab): void {
  updateTicketLayout(
    ticketId,
    (current) => ({ ...current, panes: openTab(current.panes, tab), mainHidden: tab.kind === 'chat' && current.mainHidden, chatHidden: tab.kind !== 'chat' && current.chatHidden }),
    true,
  )
}

export function setRightMainMode(ticketId: string, mode: WorkspaceTab | null): void {
  if (mode === null) {
    // Never hide both panes.
    updateTicketLayout(ticketId, (current) => ({ ...current, mainHidden: true, chatHidden: false }))
    return
  }

  openPaneTab(ticketId, builtinTab(mode))
}

/**
 * Opens the tab that fits the step when the ticket moves on. A tab the user picked stays until then, a hidden pane stays
 * hidden, and an open terminal or file is never taken away.
 */
export function syncTicketStep(ticketId: string, step: Column | string): void {
  const normalizedStep = normalizeColumn(step)
  updateTicketLayout(ticketId, (current) => {
    if (current.step === normalizedStep) {
      return current
    }

    const known = ticketId in layoutStore.getState().byTicket
    const next = { ...current, step: normalizedStep, requestingChanges: null }
    const mode = mainModeOf(current)

    if (!known && layoutStore.getState().chatFirst) {
      return { ...next, mainHidden: true }
    }

    if (known && (current.step === null || mode === null || mode === 'terminal' || mode === 'logs' || mode === 'other')) {
      return next
    }

    if (current.step !== null && defaultTabFor(current.step) === defaultTabFor(normalizedStep)) {
      return next
    }

    return { ...next, panes: openTab(current.panes, builtinTab(defaultTabFor(normalizedStep))) }
  })
}

export function toggleRightMain(ticketId: string): void {
  const current = getTicketLayout(layoutStore.getState(), ticketId)
  setRightMainMode(ticketId, mainModeOf(current) === null ? defaultTabFor(current.step) : null)
}

export function setRequestingChanges(ticketId: string, tab: WorkspaceTab | null): void {
  updateTicketLayout(ticketId, (current) => (current.requestingChanges === tab ? current : { ...current, requestingChanges: tab }))
}

export function toggleChatVisible(ticketId: string): void {
  const current = getTicketLayout(layoutStore.getState(), ticketId)

  if (!isChatVisible(current)) {
    openPaneTab(ticketId, builtinTab('chat'))
    return
  }

  updateTicketLayout(ticketId, (layout) => ({ ...layout, chatHidden: true, mainHidden: false }))
}

/** Shows the ticket's Chat and Terminal together, including when they were in the same pane. */
export function promoteTerminal(ticketId: string): void {
  updateTicketLayout(ticketId, (current) => {
    let panes = openTab(openTab(current.panes, builtinTab('chat')), builtinTab('terminal'))
    const chat = findTab(panes, 'chat')
    const terminal = findTab(panes, 'terminal')
    if (chat && terminal?.group.id === chat.group.id) {
      panes = moveTabToOtherPane(panes, chat.group.id, 'terminal')
    }

    panes = openTab(panes, builtinTab('chat'))
    return { ...current, panes, chatHidden: false, mainHidden: false }
  }, true)
}

/** Applies responsive auto-collapse on viewport resize (a narrow window hides the left sidebar when right-main is open). */
export function syncResponsiveWorkspaceLayout(ticketId: string | null): void {
  const width = viewportWidth()

  if (width > LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH) {
    return
  }

  const state = layoutStore.getState()
  const ticketLayout = getTicketLayout(state, ticketId)

  if (mainModeOf(ticketLayout) !== null && state.leftSidebarOpen) {
    setLeftSidebarOpen(false)
  }
}

export function useChatFirst(): boolean {
  return useStore(layoutStore, (s) => s.chatFirst === true)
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
