import { app, BrowserWindow, ipcMain, Notification, type IpcMainEvent, type IpcMainInvokeEvent } from 'electron'
import { join } from 'node:path'
import { PROTOCOL_VERSION } from '../../terminal-daemon/src/protocol'
import { startBackend, stopBackendWhenIdle, waitUntilGone, type BackendCommand, type RunningBackend } from './backend'
import { CHANNELS } from './contract'
import { errorPage, startPage, type PageAction } from './errorPage'
import { readNote } from './note'
import { Problem, toProblem } from './problem'
import { removeOldRuntimes } from './runtimeFiles'
import { findBackend, runtimeRoot, useDataFolder } from './settings'
import { isUpdateMode, readUpdateMode, updateNotices, writeUpdateMode } from './updateMode'
import { canReplaceItself, findUpdater } from './updater'
import { Updates } from './updates'
import { bringToFront, openWindow, setMenu } from './window'

const APP_ID = 'io.github.dattrong0512.kanbanshift'

const LOST = new Problem('KanbanShift stopped.', 'Agents in a terminal go on. Try again to start KanbanShift.')
const PAGE_LOST = new Problem('KanbanShift could not show its page.', 'Try again.')

let window: BrowserWindow | null = null
let backend: BackendCommand | null = null
// Null while the window shows a page of its own, so nothing else can use the app then.
let origin: string | null = null
let watch: AbortController | null = null
let connecting = false
const notifications = new Set<Notification>()

function showWindow(): void {
  if (window) {
    bringToFront(window)
    return
  }

  window = openWindow({ origin: () => origin, action: act, broken: () => showProblem(PAGE_LOST) })
  window.on('closed', () => {
    window = null
    leave()
  })
  void connect()
}

async function connect(): Promise<void> {
  leave()
  show(startPage())
  if (connecting) {
    // The window is new, and the start that already runs will use it.
    return
  }

  connecting = true
  try {
    backend = await findBackend()
    const running = await startNewest(backend)
    if (window) {
      origin = running.origin
      show(running.url)
      void follow(running.origin)
    }
  } catch (error) {
    showProblem(toProblem(error))
  } finally {
    connecting = false
  }

  if (app.isPackaged) {
    // Also an old backend can still use its folder. Then it stays until a later start.
    removeOldRuntimes(runtimeRoot(), app.getVersion()).catch(() => {})
  }
}

// After an update the backend of the old version may still run. It gives way as soon as that interrupts nothing.
async function startNewest(command: BackendCommand): Promise<RunningBackend> {
  const running = await startBackend(command, process.execPath)
  if (!app.isPackaged || running.version === app.getVersion()) {
    return running
  }

  const { stopped } = await stopBackendWhenIdle(command, PROTOCOL_VERSION).catch(() => ({ stopped: false }))
  return stopped ? startBackend(command, process.execPath) : running
}

async function follow(address: string): Promise<void> {
  watch = new AbortController()
  const { signal } = watch
  try {
    await waitUntilGone(address, signal)
  } catch {
    // The window closed or shows something else.
    return
  }

  showProblem(LOST)
}

function leave(): void {
  origin = null
  watch?.abort()
  watch = null
}

function showProblem(problem: Problem): void {
  leave()
  show(errorPage(problem))
}

function show(url: string): void {
  window?.loadURL(url).catch(() => {
    // "broken" of the window handles it.
  })
}

function act(action: PageAction): void {
  if (action === 'quit') {
    app.quit()
    return
  }

  void connect()
}

function serve(updates: Updates): void {
  if (Notification.isSupported()) {
    updates.onChange(updateNotices(join(app.getPath('userData'), 'update-notified.txt'), (version) => {
      announce(new Notification({
        title: `KanbanShift ${version} is available`,
        body: 'Open KanbanShift to see the changelog and update.'
      }))
    }))
  }
  updates.onChange((update) => {
    if (origin !== null) {
      window?.webContents.send(CHANNELS.updateChanged, update)
    }
  })
  ipcMain.handle(CHANNELS.getUpdate, (event) => {
    requirePage(event)
    return updates.update
  })
  ipcMain.handle(CHANNELS.checkForUpdate, (event) => {
    requirePage(event)
    return updates.check()
  })
  ipcMain.handle(CHANNELS.installUpdate, (event) => {
    requirePage(event)
    return updates.install()
  })
  ipcMain.handle(CHANNELS.cancelUpdate, (event) => {
    requirePage(event)
    return updates.cancel()
  })
  ipcMain.handle(CHANNELS.getUpdateMode, (event) => {
    requirePage(event)
    return updates.mode
  })
  ipcMain.handle(CHANNELS.setUpdateMode, (event, mode: unknown) => {
    requirePage(event)
    if (isUpdateMode(mode)) {
      updates.setMode(mode)
    }

    return updates.mode
  })
  ipcMain.on(CHANNELS.notify, (event, value: unknown) => {
    const note = isPage(event) ? readNote(value) : null
    if (note && Notification.isSupported()) {
      announce(new Notification({ title: note.title, body: note.body }), note.ticketId)
    }
  })
}

function announce(notification: Notification, ticketId?: string): void {
  // Without a reference it could be collected, and a click would do nothing.
  notifications.add(notification)
  notification.on('click', () => {
    showWindow()
    if (ticketId !== undefined && origin !== null) {
      window?.webContents.send(CHANNELS.openTicket, ticketId)
    }
  })
  notification.on('close', () => notifications.delete(notification))
  notification.show()
}

// Only the page of the backend, not a frame inside it and not the pages of this app.
function isPage(event: IpcMainEvent | IpcMainInvokeEvent): boolean {
  const frame = event.senderFrame
  return origin !== null && frame !== null && frame.parent === null && frame.origin === origin
}

function requirePage(event: IpcMainInvokeEvent): void {
  if (!isPage(event)) {
    throw new Error('Not allowed.')
  }
}

async function createUpdates(): Promise<Updates> {
  const modeFile = join(app.getPath('userData'), 'updates.json')
  return new Updates(findUpdater(), {
    mode: readUpdateMode(modeFile),
    saveMode: (mode) => writeUpdateMode(modeFile, mode),
    canInstall: await canReplaceItself(),
    stopBackend: async (terminalProtocol) => {
      if (!backend) {
        return { stopped: true }
      }

      const result = await stopBackendWhenIdle(backend, terminalProtocol)
      if (result.stopped) {
        // It is gone on purpose, so this is not a problem to show.
        watch?.abort()
      }

      return result
    },
    startBackend: () => void connect()
  })
}

async function run(): Promise<void> {
  await app.whenReady()
  setMenu()
  const updates = await createUpdates()
  serve(updates)
  updates.start()
  app.on('activate', showWindow)
  showWindow()
}

app.enableSandbox()
app.setAppUserModelId(APP_ID)
useDataFolder()
if (app.requestSingleInstanceLock()) {
  app.on('second-instance', () => {
    if (app.isReady()) {
      showWindow()
    }
  })
  app.on('window-all-closed', () => {
    // On macOS an app stays in the Dock without a window.
    if (process.platform !== 'darwin') {
      app.quit()
    }
  })
  void run()
} else {
  app.quit()
}
