import { useEffect } from 'react'
import { desktop, type DesktopUpdate, type KanbanShiftDesktop } from '../../lib/desktop'
import { createStore, useStore } from '../../lib/store'

const FIRST_CHECK_MS = 10_000
const CHECK_EVERY_MS = 6 * 60 * 60 * 1000

interface DesktopUpdateState {
  update: DesktopUpdate
  installing: boolean
  /** The workflow steps that the update waits for. */
  busy: string[]
}

const INITIAL: DesktopUpdateState = { update: { state: 'none' }, installing: false, busy: [] }
const store = createStore<DesktopUpdateState>(INITIAL)
let mounts = 0
let stop: (() => void) | null = null

const show = (update: DesktopUpdate) => store.setState((prev) => ({ ...prev, update }))

function watch(app: KanbanShiftDesktop): () => void {
  const off = app.onUpdate(show)
  const check = () => void app.checkForUpdate().then(show, () => undefined)
  const first = window.setTimeout(check, FIRST_CHECK_MS)
  const next = window.setInterval(check, CHECK_EVERY_MS)
  void app.getUpdate().then(show, () => undefined)
  return () => {
    off()
    window.clearTimeout(first)
    window.clearInterval(next)
  }
}

export function checkDesktopUpdate(): void {
  void desktop()?.checkForUpdate().then(show, () => undefined)
}

export function installDesktopUpdate(): void {
  const app = desktop()

  if (!app || store.getState().installing) {
    return
  }

  store.setState((prev) => ({ ...prev, installing: true, busy: [] }))
  void app.installUpdate().then(
    ({ busy }) => store.setState((prev) => ({ ...prev, installing: false, busy })),
    () => store.setState((prev) => ({ ...prev, installing: false })),
  )
}

export const forgetBusySteps = () => store.setState((prev) => ({ ...prev, busy: [] }))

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
export const resetDesktopUpdate = () => store.setState(INITIAL)
