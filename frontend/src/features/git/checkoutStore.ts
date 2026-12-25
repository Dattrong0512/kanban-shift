import { useCallback, useEffect, useMemo } from 'react'
import { ApiError, apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import { createStore, preserveArrayItems, preserveItem, useStore, type Store } from '../../lib/store'
import { useTabReturnRefresh } from '../../lib/useTabReturnRefresh'
import { discardPaths, getCheckout, listCheckouts, saveFile, saveStash, stagePaths, unstagePaths, type CheckoutState, type GitCheckout } from './checkoutApi'
import { diffViewKey, hasActiveTicketDiffStore, refreshTicketChangesForPaths } from './diffStore'
import type { DiffMode } from './gitApi'
import { setGitStatusValue } from './useGitStatus'

/** What the user started in a checkout and is still running. */
export type CheckoutWork =
  | 'branch' | 'stash' | 'discard' | 'unlock' | 'preview' | 'generate' | 'stage' | 'commit' | 'push' | 'fetch' | 'pull' | 'sync' | 'track' | 'merge' | 'updateFromBase' | 'openMain' | 'removeWorktree' | 'revert'

export interface CheckoutFailure {
  message: string
  detail: string | null
  /** The commit is safe; only the push has to run again. */
  retryPush: boolean
  /** An index.lock blocked Git, so the panel offers to look at that lock. */
  locked?: boolean
}

export interface CheckoutEntryState {
  state: CheckoutState | null
  loadError: string | null
  working: CheckoutWork | null
  notice: string | null
  failure: CheckoutFailure | null
}

interface CheckoutListState {
  list: readonly GitCheckout[] | null
  error: string | null
}

interface Entry<T> {
  store: Store<T>
  /** Goes up with every value that was applied, so an older read that arrives later is dropped. */
  version: number
  reading: Promise<void> | null
  readAgain: boolean
}

const EMPTY_ENTRY: CheckoutEntryState = { state: null, loadError: null, working: null, notice: null, failure: null }
const EMPTY_LIST: CheckoutListState = { list: null, error: null }
const emptyEntryStore = createStore(EMPTY_ENTRY)
const emptyListStore = createStore(EMPTY_LIST)
const entries = new Map<string, Entry<CheckoutEntryState>>()
const lists = new Map<string, Entry<CheckoutListState>>()
const drafts = createStore<ReadonlyMap<string, string>>(new Map())
const views = createStore<ReadonlyMap<string, { checkoutId: string | null; mode: DiffMode }>>(new Map())

const keyOf = (projectId: string, checkoutId: string) => `${projectId}/${checkoutId}`

function getEntry<T>(all: Map<string, Entry<T>>, key: string, initial: T): Entry<T> {
  let entry = all.get(key)

  if (!entry) {
    entry = { store: createStore(initial), version: 0, reading: null, readAgain: false }
    all.set(key, entry)
  }

  return entry
}

const entryOf = (projectId: string, checkoutId: string) => getEntry(entries, keyOf(projectId, checkoutId), EMPTY_ENTRY)
const listOf = (projectId: string) => getEntry(lists, projectId, EMPTY_LIST)

/**
 * Reads the value of an entry from the server. Calls during a running read lead to one more read, not to several at once,
 * and an answer is dropped when something newer was applied while it was on its way.
 */
function read<R, T>(entry: Entry<T>, request: () => Promise<R>, onValue: (value: R) => void, onError: (error: unknown) => void): Promise<void> {
  if (entry.reading) {
    entry.readAgain = true
    return entry.reading
  }

  const run = async () => {
    do {
      entry.readAgain = false
      const version = entry.version

      try {
        const value = await request()

        if (version === entry.version) {
          onValue(value)
        }
      } catch (error: unknown) {
        if (version === entry.version) {
          onError(error)
        }
      }
    } while (entry.readAgain)
  }

  entry.reading = run().finally(() => {
    entry.reading = null
  })
  return entry.reading
}

function patchEntry(entry: Entry<CheckoutEntryState>, patch: Partial<CheckoutEntryState>): void {
  entry.store.setState((prev) => ({ ...prev, ...patch }))
}

export function setCheckoutList(projectId: string, list: readonly GitCheckout[]): void {
  const entry = listOf(projectId)
  entry.version += 1
  entry.store.setState((prev) => ({ list: preserveArrayItems(prev.list ?? [], list, (c) => c.id), error: null }))
}

export function refreshCheckoutList(projectId: string): Promise<void> {
  const entry = listOf(projectId)
  return read(
    entry,
    () => listCheckouts(projectId),
    (list) => setCheckoutList(projectId, list),
    (error) => entry.store.setState((prev) => ({ ...prev, error: apiErrorMessage(error, 'Could not list the checkouts.') })),
  )
}

/** Stores what the server returned for one checkout and passes it on to everything that shows the same folder. */
export function applyCheckoutState(projectId: string, state: CheckoutState): void {
  const { checkout, status } = state
  const entry = entryOf(projectId, checkout.id)
  entry.version += 1
  entry.store.setState((prev) => ({ ...prev, state: preserveItem(prev.state, state), loadError: null }))
  listOf(projectId).store.setState((prev) => ({
    ...prev,
    list: prev.list && preserveArrayItems(prev.list, prev.list.map((c) => (c.id === checkout.id ? checkout : c)), (c) => c.id),
  }))

  if (checkout.ticketId) {
    setGitStatusValue(projectId, status, checkout.ticketId)
  }

  if (checkout.primary) {
    setGitStatusValue(projectId, status)
  }
}

export function refreshCheckout(projectId: string, checkoutId: string): Promise<void> {
  const entry = entryOf(projectId, checkoutId)
  return read(
    entry,
    () => getCheckout(projectId, checkoutId),
    (state) => applyCheckoutState(projectId, state),
    (error) => patchEntry(entry, { loadError: apiErrorMessage(error, 'Could not read this checkout.') }),
  )
}

/** Where the diffs of a checkout come from. The workspace of a ticket is read through that ticket. */
export function checkoutDiffKey(projectId: string, checkout: GitCheckout, mode: DiffMode): string {
  return diffViewKey(checkout.ticketId ? { ticketId: checkout.ticketId } : { projectId, checkoutId: checkout.id }, mode)
}

export function refreshCheckoutDiffs(projectId: string, checkout: GitCheckout, paths: readonly string[] | null = null): void {
  for (const mode of ['current', 'base'] as const) {
    const key = checkoutDiffKey(projectId, checkout, mode)

    if (hasActiveTicketDiffStore(key)) {
      void refreshTicketChangesForPaths(key, paths)
    }
  }
}

/** Stages or unstages files and updates the lists and the open diff. Throws when Git refuses. */
export async function changeStage(projectId: string, checkout: GitCheckout, paths: string[], stage: boolean): Promise<void> {
  applyCheckoutState(projectId, await (stage ? stagePaths : unstagePaths)(projectId, checkout.id, paths))
  refreshCheckoutDiffs(projectId, checkout, paths)
}

/** Saves a file that was edited in the diff and updates the lists and the open diff. Throws when it was not written. */
export async function saveEditedFile(projectId: string, checkout: GitCheckout, path: string, expected: string, content: string): Promise<void> {
  applyCheckoutState(projectId, await saveFile(projectId, checkout.id, path, expected, content))
  refreshCheckoutDiffs(projectId, checkout, [path])
}

/** Files the user wants to undo, after a confirmation. */
export interface UndoRequest {
  tracked: string[]
  /** New files. They go to the Recycle Bin. */
  created: string[]
  /** Back to the last commit. Otherwise staged changes stay. */
  includeStaged: boolean
}

/** Undoes edits and updates the lists and the open diff. Returns false when it failed; the checkout then holds the reason. */
export async function undoChanges(projectId: string, checkout: GitCheckout, request: UndoRequest): Promise<boolean> {
  const paths = [...request.tracked, ...request.created]
  const state = await runInCheckout(projectId, checkout.id, 'discard', 'Could not undo the changes.', () =>
    discardPaths(projectId, checkout.id, paths, request.includeStaged),
  )

  if (!state) {
    return false
  }

  applyCheckoutState(projectId, state)
  refreshCheckoutDiffs(projectId, state.checkout)
  void refreshCheckoutList(projectId)
  reportInCheckout(projectId, checkout.id, {
    notice: paths.length === 1 ? `Undid the changes in ${paths[0]}.` : `Undid the changes in ${paths.length} files.`,
  })
  return true
}

/** Reads the file list again and says why a file from it has no diff to show. */
export async function explainMissingDiff(projectId: string, checkout: GitCheckout, path: string): Promise<string> {
  await refreshCheckout(projectId, checkout.id)
  const files = entryOf(projectId, checkout.id).store.getState().state?.status.files.filter((f) => f.path.replace(/\/+$/, '') === path) ?? []

  if (files.length === 0) {
    return `${path} has no changes any more.`
  }

  if (files.some((f) => f.isNestedRepository)) {
    return `${path} is a separate Git repository, so its files are not shown here.`
  }

  return files.length > 1
    ? `The staged and unstaged edits of ${path} cancel each other out. It is the same as in the last commit.`
    : `Git lists ${path} as changed but finds no difference in it.`
}

function toFailure(error: unknown, fallback: string): CheckoutFailure {
  const known = error instanceof ApiError ? error : null
  return {
    message: apiErrorMessage(error, fallback),
    detail: known?.detail ?? null,
    retryPush: false,
    locked: known?.code === 'index_locked' || known?.code === 'lock_in_use',
  }
}

/**
 * Runs one user action in a checkout. Progress, result and error belong to that checkout, so they are never shown on another one.
 * Returns what `work` returned, or null when it failed.
 */
export async function runInCheckout<T>(
  projectId: string,
  checkoutId: string,
  name: CheckoutWork,
  fallback: string,
  work: () => Promise<T>,
): Promise<T | null> {
  const entry = entryOf(projectId, checkoutId)

  if (entry.store.getState().working) {
    return null
  }

  patchEntry(entry, { working: name, notice: null, failure: null })

  try {
    return await work()
  } catch (error: unknown) {
    patchEntry(entry, { failure: toFailure(error, fallback) })
    // A failed write can still change the index. Refresh both panes.
    const checkout = entry.store.getState().state?.checkout
    if (checkout) {
      refreshCheckoutDiffs(projectId, checkout)
    }
    void refreshCheckout(projectId, checkoutId)
    return null
  } finally {
    patchEntry(entry, { working: null })
  }
}

/** Puts every change of the checkout aside, also new files. Returns the reason when it failed. */
export async function stashChanges(projectId: string, checkout: GitCheckout): Promise<string | null> {
  const state = await runInCheckout(projectId, checkout.id, 'stash', 'Could not stash the changes.', () =>
    saveStash(projectId, checkout.id, getCommitDraft(projectId, checkout.id)),
  )

  if (!state) {
    return entryOf(projectId, checkout.id).store.getState().failure?.message ?? 'Another Git action is running.'
  }

  applyCheckoutState(projectId, state)
  refreshCheckoutDiffs(projectId, checkout)
  reportInCheckout(projectId, checkout.id, { notice: 'Stashed changes.' })
  return null
}

export function reportInCheckout(
  projectId: string,
  checkoutId: string,
  result: { notice: string; failure?: CheckoutFailure | null },
): void {
  patchEntry(entryOf(projectId, checkoutId), { notice: result.notice, failure: result.failure ?? null })
}

export function getCommitDraft(projectId: string, checkoutId: string): string {
  return drafts.getState().get(keyOf(projectId, checkoutId)) ?? ''
}

export function setCommitDraft(projectId: string, checkoutId: string, message: string): void {
  drafts.setState((prev) => new Map(prev).set(keyOf(projectId, checkoutId), message))
}

/** The unsent commit message of a checkout. It survives switching checkouts, tickets and closing the panel. */
export function useCommitDraft(projectId: string, checkoutId: string): string {
  return useStore(drafts, (all) => all.get(keyOf(projectId, checkoutId)) ?? '')
}

export function selectCheckout(ticketId: string, checkoutId: string | null): void {
  views.setState((prev) => new Map(prev).set(ticketId, { checkoutId, mode: 'current' }))
}

export function setCheckoutDiffMode(ticketId: string, mode: DiffMode): void {
  views.setState((prev) => new Map(prev).set(ticketId, { checkoutId: prev.get(ticketId)?.checkoutId ?? null, mode }))
}

export function useCheckoutEntry(projectId: string, checkoutId: string | null): CheckoutEntryState {
  return useStore(checkoutId ? entryOf(projectId, checkoutId).store : emptyEntryStore, (state) => state)
}

export function useCheckoutList(projectId: string | null): CheckoutListState {
  return useStore(projectId ? listOf(projectId).store : emptyListStore, (state) => state)
}

/** The checkout one ticket workspace looks at. The file list, the diff and every Git action follow it. */
export interface CheckoutView {
  /** Null until the list is loaded. */
  checkout: GitCheckout | null
  /** The checkout is the ticket's own workspace. */
  own: boolean
  mode: DiffMode
  /** The diff store with the files of this view; null when there is nothing to show yet. */
  diffKey: string | null
}

/**
 * Resolves the selected checkout of a ticket: the one the user picked, else the ticket's own, else the one with the base branch.
 * `hasWorkspace` lets the ticket's own diff load before the list of checkouts is known.
 */
export function useCheckoutView(projectId: string | null, ticketId: string | null, hasWorkspace: boolean): CheckoutView {
  const { list } = useCheckoutList(projectId)
  const selected = useStore(views, (all) => (ticketId ? all.get(ticketId) : undefined))

  return useMemo(() => {
    const mode = selected?.mode ?? 'current'
    const checkout =
      list?.find((c) => c.id === selected?.checkoutId) ??
      list?.find((c) => c.ticketId === ticketId) ??
      list?.find((c) => c.holdsBase) ??
      list?.find((c) => c.primary) ??
      null

    if (!projectId || !ticketId) {
      return { checkout: null, own: false, mode, diffKey: null }
    }

    if (!checkout) {
      return { checkout, own: true, mode, diffKey: hasWorkspace ? diffViewKey({ ticketId }, mode) : null }
    }

    return { checkout, own: checkout.ticketId === ticketId, mode, diffKey: checkoutDiffKey(projectId, checkout, mode) }
  }, [projectId, ticketId, hasWorkspace, list, selected])
}

const REPOSITORY_EVENTS = ['GitChanged', 'SessionChanged', 'TerminalChanged', 'WorkflowChanged'] as const

interface GitChangedPayload {
  workspaceId?: string
  ticketId?: string
  paths?: readonly string[] | null
}

/** The changed paths of a `GitChanged` event of this checkout (null = anything), or undefined when it is about another folder. */
function changedPathsIn(event: EventEnvelope, projectId: string, checkout: GitCheckout): readonly string[] | null | undefined {
  const payload = event.payload as GitChangedPayload | null | undefined
  const workspaceId = payload?.ticketId ?? event.ticketId ?? payload?.workspaceId

  if (workspaceId !== checkout.ticketId && !(checkout.primary && workspaceId === projectId)) {
    return undefined
  }

  return payload?.paths?.length ? payload.paths : null
}

/**
 * Keeps the checkouts and the diff of the selected one current from the existing Git events, without polling.
 * Mounted once per ticket workspace, also while the Git panel is hidden.
 */
export function useSyncCheckouts(projectId: string | null, checkout: GitCheckout | null, rt: Realtime | null): void {
  const ticketId = checkout?.ticketId ?? null

  useEffect(() => {
    if (projectId) {
      void refreshCheckoutList(projectId)
    }
  }, [projectId])

  // The files of a ticket workspace are only announced to those who follow that ticket.
  useEffect(() => (rt && ticketId ? rt.subscribeTicket(ticketId) : undefined), [rt, ticketId])

  const refreshCheckouts = useCallback(() => {
    if (!projectId) {
      return
    }

    void refreshCheckoutList(projectId)

    if (checkout && entryOf(projectId, checkout.id).store.getListenerCount() > 0) {
      void refreshCheckout(projectId, checkout.id)
    }
  }, [projectId, checkout])

  const handleEvents = useCallback(
    (events?: EventEnvelope[]) => {
      if (!projectId || !checkout || !events) {
        refreshCheckouts()

        if (projectId && checkout) {
          refreshCheckoutDiffs(projectId, checkout)
        }

        return
      }

      const changes = events
        .filter((e) => e.type === 'GitChanged')
        .map((e) => changedPathsIn(e, projectId, checkout))
        .filter((paths) => paths !== undefined)
      // Without paths the event is about Git itself, such as a commit or a new branch, and every checkout shares that.
      const onlyFiles = events.every((e) => e.type === 'GitChanged' && (e.payload as GitChangedPayload | null)?.paths?.length)

      if (changes.length > 0) {
        refreshCheckoutDiffs(projectId, checkout, changes.includes(null) ? null : changes.flatMap((paths) => paths ?? []))
      }

      if (changes.length > 0 || !onlyFiles) {
        refreshCheckouts()
      }
    },
    [projectId, checkout, refreshCheckouts],
  )

  useRealtimeEvents(rt, REPOSITORY_EVENTS, projectId, handleEvents)

  const handleReturn = useCallback(() => {
    refreshCheckouts()

    // Events can be missed while the app is in the background.
    if (projectId && checkout) {
      refreshCheckoutDiffs(projectId, checkout)
    }
  }, [projectId, checkout, refreshCheckouts])

  useTabReturnRefresh(handleReturn, projectId !== null)
}

/** For test isolation. */
export function resetCheckoutStore(): void {
  entries.clear()
  lists.clear()
  drafts.setState(new Map())
  views.setState(new Map())
}
