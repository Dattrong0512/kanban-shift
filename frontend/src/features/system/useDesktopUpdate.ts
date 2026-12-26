import { useEffect } from 'react'
import { desktop, type DesktopUpdate, type KanbanShiftDesktop, type UpdateMode } from '../../lib/desktop'
import { createStore, useStore } from '../../lib/store'

const LATER_KEY = 'kanbanshift.updateLater'
const LATER_MS = 24 * 60 * 60 * 1000

interface Later {
  version: string
  until: number
}

interface DesktopUpdateState {
  update: DesktopUpdate
  /** Null until KanbanShift Desktop answered. */
  mode: UpdateMode | null
  later: Later | null
}

const store = createStore<DesktopUpdateState>({ update: { state: 'none' }, mode: null, later: readLater() })
let mounts = 0
let stop: (() => void) | null = null

function readLater(): Later | null {
  try {
    const later = JSON.parse(localStorage.getItem(LATER_KEY) ?? 'null') as Later | null
    return later && typeof later.version === 'string' && typeof later.until === 'number' ? later : null
  } catch {
    return null
  }
}

const show = (update: DesktopUpdate) => store.setState((prev) => ({ ...prev, update }))
const showMode = (mode: UpdateMode) => store.setState((prev) => ({ ...prev, mode }))

/** KanbanShift Desktop looks for updates on its own. The page only shows what it finds. */
function watch(app: KanbanShiftDesktop): () => void {
  void app.getUpdate().then(show, () => undefined)
  void app.getUpdateMode().then(showMode, () => undefined)
  return app.onUpdate(show)
}

export const checkDesktopUpdate = () => void desktop()?.checkForUpdate().then(show, () => undefined)
export const installDesktopUpdate = () => void desktop()?.installUpdate().then(show, () => undefined)
export const setDesktopUpdateMode = (mode: UpdateMode) => void desktop()?.setUpdateMode(mode).then(showMode, () => undefined)

/** Hides the notice of this version for a day, and ends the wait for a restart. */
export function postponeDesktopUpdate(version: string): void {
  const later = { version, until: Date.now() + LATER_MS }

  try {
    localStorage.setItem(LATER_KEY, JSON.stringify(later))
  } catch {
    /* storage disabled */
  }

  store.setState((prev) => ({ ...prev, later }))
  void desktop()?.cancelUpdate().then(show, () => undefined)
}

export const isPostponed = ({ update, later }: Pick<DesktopUpdateState, 'update' | 'later'>): boolean =>
  (update.state === 'available' || update.state === 'ready') && later !== null && later.version === update.version && Date.now() < later.until

export function useDesktopUpdate(): DesktopUpdateState {
  useEffect(() => {
    const app = desktop()
    mounts += 1

    if (app && !stop) {
      stop = watch(app)
    }

    return () => {
      mounts -= 1

      if (mounts === 0) {
        stop?.()
        stop = null
      }
    }
  }, [])

  return useStore(store, (state) => state)
}

/** For test isolation. */
export const resetDesktopUpdate = () => store.setState({ update: { state: 'none' }, mode: null, later: null })
