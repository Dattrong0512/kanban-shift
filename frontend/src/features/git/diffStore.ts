import { apiErrorMessage } from '../../lib/api'
import { createStore, preserveArrayItems, preserveItem, shallowEqual, useStore, type Store } from '../../lib/store'
import { getCheckoutChanges } from './checkoutApi'
import { shouldAutoCollapse, sortDiffs } from './diffFiles'
import {
  getTicketChanges,
  normalizeRepoPathKey,
  type DiffMode,
  type TicketDiffStats,
  type WorkspaceChangesDto,
  type WorkspaceFileChangeDto,
} from './gitApi'

export type DiffDisplayMode = 'split' | 'unified'

export interface DiffViewPrefs {
  mode: DiffDisplayMode
  wrapText: boolean
  /** Shows one file at a time instead of all of them. */
  oneFile: boolean
}

export const DIFF_VIEW_PREFS_STORAGE_KEY = 'kanbanshift.diffViewPrefs.v1'
const WIDE_VIEWPORT_MIN_WIDTH = 900

function defaultDiffDisplayMode(): DiffDisplayMode {
  if (typeof window !== 'undefined' && typeof window.innerWidth === 'number' && window.innerWidth < WIDE_VIEWPORT_MIN_WIDTH) {
    return 'unified'
  }

  return 'split'
}

function createDefaultPrefs(): DiffViewPrefs {
  return {
    mode: defaultDiffDisplayMode(),
    wrapText: true,
    oneFile: false,
  }
}

function loadPersistedPrefs(): DiffViewPrefs {
  const defaults = createDefaultPrefs()

  if (typeof window === 'undefined' || !window.localStorage) {
    return defaults
  }

  try {
    const raw = window.localStorage.getItem(DIFF_VIEW_PREFS_STORAGE_KEY)

    if (!raw) {
      return defaults
    }

    const parsed = JSON.parse(raw) as Partial<DiffViewPrefs> | null

    if (!parsed || typeof parsed !== 'object') {
      return defaults
    }

    return {
      mode: parsed.mode === 'split' || parsed.mode === 'unified' ? parsed.mode : defaults.mode,
      wrapText: typeof parsed.wrapText === 'boolean' ? parsed.wrapText : defaults.wrapText,
      oneFile: parsed.oneFile === true,
    }
  } catch {
    return defaults
  }
}

function persistPrefs(prefs: DiffViewPrefs): void {
  if (typeof window === 'undefined' || !window.localStorage) {
    return
  }

  try {
    window.localStorage.setItem(DIFF_VIEW_PREFS_STORAGE_KEY, JSON.stringify(prefs))
  } catch {
    // Storage quota or private mode: keep in-memory state cleanly.
  }
}

const diffPrefsStore = createStore<DiffViewPrefs>(loadPersistedPrefs())

export function getDiffViewPrefs(): DiffViewPrefs {
  return diffPrefsStore.getState()
}

export function useDiffViewPrefs(): DiffViewPrefs {
  return useStore(diffPrefsStore, (state) => state, shallowEqual)
}

export function setDiffViewMode(mode: DiffDisplayMode): void {
  diffPrefsStore.setState((prev) => {
    if (prev.mode === mode) {
      return prev
    }

    const next: DiffViewPrefs = { ...prev, mode }
    persistPrefs(next)
    return next
  })
}

export function setDiffOneFile(oneFile: boolean): void {
  diffPrefsStore.setState((prev) => {
    if (prev.oneFile === oneFile) {
      return prev
    }

    const next: DiffViewPrefs = { ...prev, oneFile }
    persistPrefs(next)
    return next
  })
}

export function setDiffWrapText(wrapText: boolean): void {
  diffPrefsStore.setState((prev) => {
    if (prev.wrapText === wrapText) {
      return prev
    }

    const next: DiffViewPrefs = { ...prev, wrapText }
    persistPrefs(next)
    return next
  })
}

export function resetDiffViewPrefs(): void {
  if (typeof window !== 'undefined' && window.localStorage) {
    try {
      window.localStorage.removeItem(DIFF_VIEW_PREFS_STORAGE_KEY)
    } catch {
      // Ignore storage failures during reset.
    }
  }

  diffPrefsStore.setState(createDefaultPrefs())
}

export interface TicketDiffState {
  changes: WorkspaceChangesDto | null
  files: readonly WorkspaceFileChangeDto[]
  loading: boolean
  refreshing: boolean
  error: string | null
  activeFilePath: string | null
  collapsedPaths: ReadonlySet<string>
  userToggledPaths: ReadonlyMap<string, boolean>
  loadingPaths: ReadonlySet<string>
  lastUpdatedAt: number
}

export interface WorkspaceChangesSlice {
  changes: WorkspaceChangesDto | null
  files: readonly WorkspaceFileChangeDto[]
  loading: boolean
  refreshing: boolean
  error: string | null
  loadingPaths: ReadonlySet<string>
}

/** What one diff store holds: the files of a ticket's own workspace, or of a checkout without a ticket. */
type DiffSource = { mode: DiffMode; ticketId: string } | { mode: DiffMode; projectId: string; checkoutId: string }

const CHECKOUT_KEY = 'checkout:'
const BASE_KEY = ':base'

/**
 * The store key of a view. Every checkout and mode has its own store, so a late answer can only reach the view that asked for it.
 * The uncommitted files of a ticket keep the plain ticket id as their key.
 */
export function diffViewKey(source: { ticketId: string } | { projectId: string; checkoutId: string }, mode: DiffMode): string {
  const owner =
    'ticketId' in source
      ? source.ticketId
      : `${CHECKOUT_KEY}${encodeURIComponent(source.projectId)}:${encodeURIComponent(source.checkoutId)}`
  return mode === 'base' ? `${owner}${BASE_KEY}` : owner
}

function diffSource(key: string): DiffSource {
  const mode: DiffMode = key.endsWith(BASE_KEY) ? 'base' : 'current'
  const owner = mode === 'base' ? key.slice(0, -BASE_KEY.length) : key

  if (!owner.startsWith(CHECKOUT_KEY)) {
    return { mode, ticketId: owner }
  }

  const [projectId, checkoutId] = owner.slice(CHECKOUT_KEY.length).split(':')
  return { mode, projectId: decodeURIComponent(projectId!), checkoutId: decodeURIComponent(checkoutId!) }
}

/** Only ticket workspaces can answer for some paths, or with the full text of a file that was left out. */
export function canLoadPaths(key: string): boolean {
  return !key.startsWith(CHECKOUT_KEY)
}

function requestChanges(
  key: string,
  options: { paths?: readonly string[]; force?: boolean; signal?: AbortSignal } = {},
): Promise<WorkspaceChangesDto> {
  const source = diffSource(key)

  return 'ticketId' in source
    ? getTicketChanges(source.ticketId, { mode: source.mode, includeContent: true, ...options })
    : getCheckoutChanges(source.projectId, source.checkoutId, source.mode, options.signal)
}

const EMPTY_FILES: readonly WorkspaceFileChangeDto[] = []
const EMPTY_COLLAPSED: ReadonlySet<string> = new Set<string>()
const EMPTY_LOADING_PATHS: ReadonlySet<string> = new Set<string>()
const EMPTY_USER_TOGGLED: ReadonlyMap<string, boolean> = new Map<string, boolean>()

function createInitialTicketDiffState(): TicketDiffState {
  return {
    changes: null,
    files: EMPTY_FILES,
    loading: false,
    refreshing: false,
    error: null,
    activeFilePath: null,
    collapsedPaths: EMPTY_COLLAPSED,
    userToggledPaths: EMPTY_USER_TOGGLED,
    loadingPaths: EMPTY_LOADING_PATHS,
    lastUpdatedAt: 0,
  }
}

interface PendingRefreshBatch {
  full: boolean
  paths: Set<string>
  promise: Promise<void>
  resolve: () => void
}

interface TicketDiffEntry {
  store: Store<TicketDiffState>
  requestId: number
  abortController: AbortController | null
  pendingUpdaters: Array<(prev: TicketDiffState) => TicketDiffState>
  rafHandle: number | null
  pendingRefresh: PendingRefreshBatch | null
  /** Files that changed while a full load was on its way. Its answer may still have their old content. */
  changedDuringLoad: Set<string>
  /** The newest request of each path, so an older answer that arrives later is dropped. */
  pathRequests: Map<string, symbol>
}

export const MAX_CACHED_TICKET_DIFF_ENTRIES = 8

const emptyTicketStore = createStore<TicketDiffState>(createInitialTicketDiffState())
const ticketEntries = new Map<string, TicketDiffEntry>()

function touchEntry(ticketId: string, entry: TicketDiffEntry): void {
  ticketEntries.delete(ticketId)
  ticketEntries.set(ticketId, entry)
}

function disposeEntry(entry: TicketDiffEntry): void {
  entry.abortController?.abort()
  entry.abortController = null

  if (entry.rafHandle !== null) {
    cancelFrame(entry.rafHandle)
    entry.rafHandle = null
  }

  if (entry.pendingRefresh) {
    entry.pendingRefresh.resolve()
    entry.pendingRefresh = null
  }

  entry.pendingUpdaters = []
  entry.requestId += 1
  entry.store.setState(createInitialTicketDiffState())
}

function evictExcessEntries(protectedTicketId: string): void {
  if (ticketEntries.size <= MAX_CACHED_TICKET_DIFF_ENTRIES) {
    return
  }

  for (const [id, candidate] of ticketEntries) {
    if (ticketEntries.size <= MAX_CACHED_TICKET_DIFF_ENTRIES) {
      break
    }

    if (id === protectedTicketId) {
      continue
    }

    if (candidate.store.getListenerCount() > 0) {
      continue
    }

    ticketEntries.delete(id)
    disposeEntry(candidate)
  }
}

function getOrCreateEntry(ticketId: string): TicketDiffEntry {
  let entry = ticketEntries.get(ticketId)

  if (entry) {
    touchEntry(ticketId, entry)
    return entry
  }

  entry = {
    store: createStore<TicketDiffState>(createInitialTicketDiffState(), () => {
      evictExcessEntries('')
    }),
    requestId: 0,
    abortController: null,
    pendingUpdaters: [],
    rafHandle: null,
    pendingRefresh: null,
    changedDuringLoad: new Set(),
    pathRequests: new Map(),
  }
  ticketEntries.set(ticketId, entry)
  evictExcessEntries(ticketId)
  return entry
}

/** Returns the number of per-ticket diff stores currently cached (bounded by LRU eviction). */
export function getCachedDiffTicketCount(): number {
  return ticketEntries.size
}

function getTicketStore(ticketId: string | null): Store<TicketDiffState> {
  if (!ticketId) {
    return emptyTicketStore
  }

  return getOrCreateEntry(ticketId).store
}

function scheduleFrame(cb: () => void): number {
  if (typeof window !== 'undefined' && typeof window.requestAnimationFrame === 'function') {
    return window.requestAnimationFrame(cb)
  }

  return globalThis.setTimeout(cb, 16) as unknown as number
}

function cancelFrame(handle: number): void {
  if (typeof window !== 'undefined' && typeof window.cancelAnimationFrame === 'function') {
    window.cancelAnimationFrame(handle)
    return
  }

  globalThis.clearTimeout(handle as unknown as ReturnType<typeof setTimeout>)
}

function flushEntry(entry: TicketDiffEntry): void {
  if (entry.rafHandle !== null) {
    cancelFrame(entry.rafHandle)
    entry.rafHandle = null
  }

  if (entry.pendingUpdaters.length === 0) {
    return
  }

  const queue = entry.pendingUpdaters
  entry.pendingUpdaters = []
  entry.store.setState((prev) => {
    let current = prev

    for (const updater of queue) {
      current = updater(current)
    }

    return current
  })
}

/** Coalesces rapid per-ticket diff store mutations into a single animation frame commit. */
function enqueueCoalescedUpdate(ticketId: string, updater: (prev: TicketDiffState) => TicketDiffState): void {
  const entry = getOrCreateEntry(ticketId)
  entry.pendingUpdaters.push(updater)

  if (entry.rafHandle === null) {
    entry.rafHandle = scheduleFrame(() => {
      entry.rafHandle = null
      flushEntry(entry)
    })
  }
}

/** Flushes queued rAF-coalesced diff store updates immediately (useful in tests or synchronous handoffs). */
export function flushDiffStoreUpdates(ticketId?: string): void {
  if (ticketId) {
    const entry = ticketEntries.get(ticketId)

    if (entry) {
      flushEntry(entry)
    }

    return
  }

  for (const entry of ticketEntries.values()) {
    flushEntry(entry)
  }
}

function computeNextCollapsedPaths(
  files: readonly WorkspaceFileChangeDto[],
  prevCollapsed: ReadonlySet<string>,
  userToggled: ReadonlyMap<string, boolean>,
): ReadonlySet<string> {
  const next = new Set<string>()

  for (const file of files) {
    const explicit = userToggled.get(file.path)

    if (explicit !== undefined) {
      if (explicit) {
        next.add(file.path)
      }

      continue
    }

    if (shouldAutoCollapse(file)) {
      next.add(file.path)
    }
  }

  if (next.size === prevCollapsed.size) {
    let identical = true

    for (const p of next) {
      if (!prevCollapsed.has(p)) {
        identical = false
        break
      }
    }

    if (identical) {
      return prevCollapsed
    }
  }

  return next
}

function applySnapshotToState(
  prev: TicketDiffState,
  incoming: WorkspaceChangesDto,
): TicketDiffState {
  const sortedIncoming = sortDiffs(incoming.files)
  const files = preserveArrayItems(prev.files, sortedIncoming, (file) => file.path)
  const normalizedChanges: WorkspaceChangesDto = {
    ...incoming,
    files: [...files],
  }
  const nextChanges = preserveItem(prev.changes, normalizedChanges)
  const collapsedPaths = computeNextCollapsedPaths(files, prev.collapsedPaths, prev.userToggledPaths)

  let activeFilePath = prev.activeFilePath

  if (activeFilePath && !files.some((f) => f.path === activeFilePath)) {
    activeFilePath = files[0]?.path ?? null
  } else if (!activeFilePath && files.length > 0) {
    activeFilePath = files[0]!.path
  }

  return {
    ...prev,
    changes: nextChanges,
    files,
    loading: false,
    refreshing: false,
    error: null,
    activeFilePath,
    collapsedPaths,
    lastUpdatedAt: Date.now(),
  }
}

function mergePartialIntoState(
  prev: TicketDiffState,
  partial: WorkspaceChangesDto,
  requestedPaths: readonly string[],
): TicketDiffState {
  const byKey = new Map<string, WorkspaceFileChangeDto>()

  for (const file of prev.files) {
    byKey.set(normalizeRepoPathKey(file.path).toLowerCase(), file)
  }

  for (const requested of requestedPaths) {
    byKey.delete(normalizeRepoPathKey(requested).toLowerCase())
  }

  for (const incoming of partial.files) {
    const key = normalizeRepoPathKey(incoming.path).toLowerCase()
    const existing = prev.files.find((f) => normalizeRepoPathKey(f.path).toLowerCase() === key)
    byKey.set(key, preserveItem(existing, incoming))
  }

  const mergedSorted = sortDiffs([...byKey.values()])
  const files = preserveArrayItems(prev.files, mergedSorted, (file) => file.path)
  let totalAdditions = 0
  let totalDeletions = 0

  for (const file of files) {
    totalAdditions += file.additions
    totalDeletions += file.deletions
  }

  const mergedChanges: WorkspaceChangesDto = {
    mode: partial.mode,
    baseRef: partial.baseRef,
    mergeBaseSha: partial.mergeBaseSha ?? prev.changes?.mergeBaseSha ?? null,
    headSha: partial.headSha ?? prev.changes?.headSha ?? null,
    generation: Math.max(partial.generation, prev.changes?.generation ?? 0),
    totalFiles: files.length,
    totalAdditions,
    totalDeletions,
    contentBudgetBytes: partial.contentBudgetBytes || prev.changes?.contentBudgetBytes || 0,
    contentUsedBytes: partial.contentUsedBytes || prev.changes?.contentUsedBytes || 0,
    files: [...files],
  }

  const collapsedPaths = computeNextCollapsedPaths(files, prev.collapsedPaths, prev.userToggledPaths)

  let activeFilePath = prev.activeFilePath

  if (activeFilePath && !files.some((f) => f.path === activeFilePath)) {
    activeFilePath = files[0]?.path ?? null
  } else if (!activeFilePath && files.length > 0) {
    activeFilePath = files[0]!.path
  }

  return {
    ...prev,
    changes: preserveItem(prev.changes, mergedChanges),
    files,
    loading: false,
    refreshing: false,
    error: null,
    activeFilePath,
    collapsedPaths,
    lastUpdatedAt: Date.now(),
  }
}

/** Returns true when a ticket currently has active subscribers or loaded diff data in the store. */
export function hasActiveTicketDiffStore(ticketId: string | null): boolean {
  if (!ticketId) {
    return false
  }

  const entry = ticketEntries.get(ticketId)

  if (!entry) {
    return false
  }

  return entry.store.getListenerCount() > 0 || entry.store.getState().changes !== null
}

/** Directly injects or updates a ticket's changes snapshot using rAF-coalesced state updates. */
export function setTicketChangesSnapshot(
  ticketId: string,
  changes: WorkspaceChangesDto,
  opts?: { immediate?: boolean },
): void {
  const updater = (prev: TicketDiffState) => applySnapshotToState(prev, changes)

  if (opts?.immediate) {
    const entry = getOrCreateEntry(ticketId)
    flushEntry(entry)
    entry.store.setState(updater)
    return
  }

  enqueueCoalescedUpdate(ticketId, updater)
}

/** Loads every changed file of a view (see `diffViewKey`) in one request. */
export async function loadTicketChanges(
  ticketId: string,
  opts?: {
    silent?: boolean
  },
): Promise<WorkspaceChangesDto | null> {
  const entry = getOrCreateEntry(ticketId)
  entry.abortController?.abort()
  const controller = new AbortController()
  entry.abortController = controller
  const requestId = ++entry.requestId
  entry.changedDuringLoad.clear()

  entry.store.setState((prev) => ({
    ...prev,
    loading: !opts?.silent && prev.changes === null,
    refreshing: prev.changes !== null,
    error: prev.changes === null ? null : prev.error,
  }))

  try {
    const incoming = await requestChanges(ticketId, { signal: controller.signal })

    if (requestId !== entry.requestId || controller.signal.aborted) {
      return null
    }

    // Read the files that changed meanwhile again and show both answers at once, so old content never comes back.
    const changed = [...entry.changedDuringLoad]
    entry.changedDuringLoad.clear()
    const newer = changed.length > 0 ? await requestChanges(ticketId, { paths: changed, signal: controller.signal }).catch(() => null) : null

    if (requestId !== entry.requestId || controller.signal.aborted) {
      return null
    }

    if (entry.abortController === controller) {
      entry.abortController = null
    }

    enqueueCoalescedUpdate(ticketId, (prev) => {
      const next = applySnapshotToState(prev, incoming)
      return newer ? mergePartialIntoState(next, newer, changed) : next
    })

    if (entry.changedDuringLoad.size > 0) {
      void refreshTicketChangesForPaths(ticketId, [...entry.changedDuringLoad])
      entry.changedDuringLoad.clear()
    }

    return incoming
  } catch (error) {
    if (requestId !== entry.requestId || controller.signal.aborted) {
      return null
    }

    if (entry.abortController === controller) {
      entry.abortController = null
    }

    entry.changedDuringLoad.clear()
    const message = apiErrorMessage(error, 'Could not load workspace changes.')
    enqueueCoalescedUpdate(ticketId, (prev) => ({
      ...prev,
      loading: false,
      refreshing: false,
      error: message,
    }))
    return null
  }
}

async function executeRefreshTicketChangesForPaths(
  ticketId: string,
  paths: readonly string[] | null,
): Promise<void> {
  const entry = ticketEntries.get(ticketId)

  if (!entry) {
    return
  }

  const state = entry.store.getState()

  if (!paths || paths.length === 0 || state.changes === null || !canLoadPaths(ticketId)) {
    await loadTicketChanges(ticketId, { silent: true })
    return
  }

  const uniquePaths = [...new Set(paths.map((p) => normalizeRepoPathKey(p)).filter(Boolean))]

  if (uniquePaths.length === 0) {
    await loadTicketChanges(ticketId, { silent: true })
    return
  }

  if (entry.abortController) {
    uniquePaths.forEach((path) => entry.changedDuringLoad.add(path))
    return
  }

  const requestId = entry.requestId
  const request = Symbol('paths')
  uniquePaths.forEach((path) => entry.pathRequests.set(path, request))

  try {
    const partial = await requestChanges(ticketId, { paths: uniquePaths })
    const current = uniquePaths.filter((path) => entry.pathRequests.get(path) === request)

    if (requestId !== entry.requestId || current.length === 0) {
      return
    }

    // If HEAD or merge-base moved, run a full refresh so committed/rebased files stay accurate.
    if (
      (state.changes.headSha && partial.headSha && state.changes.headSha !== partial.headSha) ||
      (state.changes.mergeBaseSha && partial.mergeBaseSha && state.changes.mergeBaseSha !== partial.mergeBaseSha)
    ) {
      await loadTicketChanges(ticketId, { silent: true })
      return
    }

    const replaced = new Set(uniquePaths.filter((path) => !current.includes(path)).map((path) => path.toLowerCase()))
    const files = partial.files.filter((file) => !replaced.has(normalizeRepoPathKey(file.path).toLowerCase()))
    enqueueCoalescedUpdate(ticketId, (prev) => mergePartialIntoState(prev, { ...partial, files }, current))
  } catch {
    // Keep existing snapshot visible on transient incremental failure.
  } finally {
    for (const path of uniquePaths) {
      if (entry.pathRequests.get(path) === request) {
        entry.pathRequests.delete(path)
      }
    }
  }
}

/**
 * Refreshes a ticket's diff store from a `GitChanged` signal.
 * Coalesces duplicate calls emitted in the same tick (e.g. multiple subscribers receiving the same SignalR batch)
 * into a single incremental `?paths=...` fetch (or full silent refresh when `paths` is omitted).
 */
export function refreshTicketChangesForPaths(
  ticketId: string,
  paths: readonly string[] | null,
): Promise<void> {
  const entry = ticketEntries.get(ticketId)

  if (!entry) {
    return Promise.resolve()
  }

  if (entry.pendingRefresh) {
    if (!paths || paths.length === 0) {
      entry.pendingRefresh.full = true
      entry.pendingRefresh.paths.clear()
    } else if (!entry.pendingRefresh.full) {
      for (const path of paths) {
        const normalized = normalizeRepoPathKey(path)

        if (normalized) {
          entry.pendingRefresh.paths.add(normalized)
        }
      }
    }

    return entry.pendingRefresh.promise
  }

  let resolveBatch!: () => void
  const promise = new Promise<void>((resolve) => {
    resolveBatch = resolve
  })
  const batch: PendingRefreshBatch = {
    full: !paths || paths.length === 0,
    paths: new Set<string>(),
    promise,
    resolve: resolveBatch,
  }

  if (paths && paths.length > 0) {
    for (const path of paths) {
      const normalized = normalizeRepoPathKey(path)

      if (normalized) {
        batch.paths.add(normalized)
      }
    }
  }

  entry.pendingRefresh = batch
  queueMicrotask(() => {
    if (entry.pendingRefresh === batch) {
      entry.pendingRefresh = null
    }

    const effectivePaths = batch.full || batch.paths.size === 0 ? null : [...batch.paths]
    void executeRefreshTicketChangesForPaths(ticketId, effectivePaths).finally(() => {
      batch.resolve()
    })
  })

  return promise
}

/** Loads full content for a single file whose content was omitted by the batch byte budget (`force=true`). */
export async function loadOmittedFileContent(ticketId: string, path: string): Promise<void> {
  const entry = getOrCreateEntry(ticketId)

  entry.store.setState((prev) => {
    const nextLoading = new Set(prev.loadingPaths)
    nextLoading.add(path)
    return {
      ...prev,
      loadingPaths: nextLoading,
    }
  })

  try {
    const partial = await requestChanges(ticketId, { paths: [path], force: true })

    entry.store.setState((prev) => {
      const nextLoading = new Set(prev.loadingPaths)
      nextLoading.delete(path)
      const merged = mergePartialIntoState(prev, partial, [path])
      const nextUserToggled = new Map(merged.userToggledPaths)
      nextUserToggled.set(path, false)
      const nextCollapsed = new Set(merged.collapsedPaths)
      nextCollapsed.delete(path)

      return {
        ...merged,
        loadingPaths: nextLoading,
        userToggledPaths: nextUserToggled,
        collapsedPaths: nextCollapsed,
      }
    })
  } catch (error) {
    const message = apiErrorMessage(error, `Could not load full diff for ${path}.`)
    entry.store.setState((prev) => {
      const nextLoading = new Set(prev.loadingPaths)
      nextLoading.delete(path)
      return {
        ...prev,
        loadingPaths: nextLoading,
        error: message,
      }
    })
  }
}

export function setActiveFileInView(ticketId: string, path: string | null, opts?: { immediate?: boolean }): void {
  const updater = (prev: TicketDiffState): TicketDiffState => {
    if (prev.activeFilePath === path) {
      return prev
    }

    return {
      ...prev,
      activeFilePath: path,
    }
  }

  if (opts?.immediate) {
    const entry = getOrCreateEntry(ticketId)
    entry.store.setState(updater)
    return
  }

  enqueueCoalescedUpdate(ticketId, updater)
}

export function setDiffPathCollapsed(ticketId: string, path: string, collapsed: boolean): void {
  const entry = getOrCreateEntry(ticketId)
  entry.store.setState((prev) => {
    const isCurrentlyCollapsed = prev.collapsedPaths.has(path)
    const nextUserToggled = new Map(prev.userToggledPaths)
    nextUserToggled.set(path, collapsed)

    if (isCurrentlyCollapsed === collapsed && prev.userToggledPaths.get(path) === collapsed) {
      return prev
    }

    const nextCollapsed = new Set(prev.collapsedPaths)

    if (collapsed) {
      nextCollapsed.add(path)
    } else {
      nextCollapsed.delete(path)
    }

    return {
      ...prev,
      collapsedPaths: nextCollapsed,
      userToggledPaths: nextUserToggled,
    }
  })
}

export function toggleDiffPathCollapsed(ticketId: string, path: string): void {
  const entry = getOrCreateEntry(ticketId)
  const currentlyCollapsed = entry.store.getState().collapsedPaths.has(path)
  setDiffPathCollapsed(ticketId, path, !currentlyCollapsed)
}

export function expandAllDiffPaths(ticketId: string): void {
  const entry = getOrCreateEntry(ticketId)
  entry.store.setState((prev) => {
    const nextUserToggled = new Map(prev.userToggledPaths)

    for (const file of prev.files) {
      nextUserToggled.set(file.path, false)
    }

    return {
      ...prev,
      collapsedPaths: new Set<string>(),
      userToggledPaths: nextUserToggled,
    }
  })
}

export function collapseAllDiffPaths(ticketId: string): void {
  const entry = getOrCreateEntry(ticketId)
  entry.store.setState((prev) => {
    const nextCollapsed = new Set<string>()
    const nextUserToggled = new Map(prev.userToggledPaths)

    for (const file of prev.files) {
      nextCollapsed.add(file.path)
      nextUserToggled.set(file.path, true)
    }

    return {
      ...prev,
      collapsedPaths: nextCollapsed,
      userToggledPaths: nextUserToggled,
    }
  })
}

export function hasFileDiff(key: string, path: string): boolean {
  return ticketEntries.get(key)?.store.getState().files.some((file) => file.path === path) ?? false
}

/** Atomic selector for a ticket's workspace changes and file list. */
export function useWorkspaceChanges(ticketId: string | null): WorkspaceChangesSlice {
  const store = getTicketStore(ticketId)
  return useStore(
    store,
    (state): WorkspaceChangesSlice => ({
      changes: state.changes,
      files: state.files,
      loading: state.loading,
      refreshing: state.refreshing,
      error: state.error,
      loadingPaths: state.loadingPaths,
    }),
    shallowEqual,
  )
}

/** Atomic selector for aggregate diff stats (`filesChanged`, `linesAdded`, `linesRemoved`). */
export function useWorkspaceDiffStats(ticketId: string | null): TicketDiffStats {
  const store = getTicketStore(ticketId)
  return useStore(
    store,
    (state): TicketDiffStats => {
      if (!state.changes) {
        return {
          filesChanged: 0,
          linesAdded: null,
          linesRemoved: null,
        }
      }

      const nestedRepositories = state.changes.files.filter((f) => f.kind === 'nestedRepository').length

      return {
        filesChanged: Math.max(0, state.changes.totalFiles - nestedRepositories),
        linesAdded: state.changes.totalAdditions,
        linesRemoved: state.changes.totalDeletions,
        ...(nestedRepositories > 0 ? { nestedRepositories } : {}),
      }
    },
    shallowEqual,
  )
}

/** Atomic selector for the file path currently centered/active in the MultiFileDiffFeed viewport. */
export function useActiveFileInView(ticketId: string | null): string | null {
  const store = getTicketStore(ticketId)
  return useStore(store, (state) => state.activeFilePath)
}

/** Atomic selector for the set of currently collapsed diff file paths. */
export function useCollapsedDiffPaths(ticketId: string | null): ReadonlySet<string> {
  const store = getTicketStore(ticketId)
  return useStore(store, (state) => state.collapsedPaths)
}

/** Clears all per-ticket diff stores and pending rAF handles (for test isolation). */
export function resetDiffStore(): void {
  for (const entry of ticketEntries.values()) {
    disposeEntry(entry)
  }

  ticketEntries.clear()
}
