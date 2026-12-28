import { app, BrowserWindow, dialog, ipcMain, Notification, systemPreferences, type IpcMainEvent, type IpcMainInvokeEvent } from 'electron'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { PROTOCOL_VERSION } from '../../terminal-daemon/src/protocol'
import { startBackend, stopBackendWhenIdle, waitUntilGone, type BackendCommand, type RunningBackend } from './backend'
import { CHANNELS, type DesktopUpdate, type MicrophoneAccess } from './contract'
import { Dictation, dictationHelp } from './dictation'
import { errorPage, startPage, type PageAction } from './errorPage'
import { isLanguage, LANGUAGE_FILE, LanguageSetting } from './language'
import { MicrophoneGate, systemAllowsMicrophone } from './microphone'
import { readNote } from './note'
import { Problem, toProblem } from './problem'
import { removeOldRuntimes } from './runtimeFiles'
import { findBackend, runtimeRoot, useDataFolder } from './settings'
import { text, translate } from './text'
import { isUpdateMode, readUpdateMode, updateNotices, writeUpdateMode } from './updateMode'
import { canReplaceItself, findUpdater } from './updater'
import { localizeUpdate, Updates } from './updates'
import { findEngine } from './whisper'
import { bringToFront, openWindow, setMenu } from './window'

const APP_ID = 'io.github.dattrong0512.kanbanshift'
const QUIT_LIMIT_MS = 5000

const LOST = new Problem(text('problem.lost'), text('problem.lost.hint'))
const PAGE_LOST = new Problem(text('problem.page'), text('problem.again'))

// Set before anything can open a window.
let languageSetting: LanguageSetting
let dictation: Dictation
const microphone = new MicrophoneGate()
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

  window = openWindow({
    origin: () => origin,
    action: act,
    broken: () => showProblem(PAGE_LOST),
    replaced: stopDictation,
    allowsMicrophone: (request) => microphone.allows(request, origin)
  })
  window.on('closed', () => {
    window = null
    leave()
  })
  void connect()
}

async function connect(): Promise<void> {
  leave()
  show(startPage(languageSetting.current.language))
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
  stopDictation()
}

// The page that asked is gone, so nobody may get its text.
function stopDictation(): void {
  microphone.close()
  dictation.cancel()
}

function showProblem(problem: Problem): void {
  leave()
  show(errorPage(problem, languageSetting.current.language))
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
  const localize = (update: DesktopUpdate) => localizeUpdate(update, languageSetting.current.language)
  const sendUpdate = (update: DesktopUpdate) => {
    if (origin !== null) {
      window?.webContents.send(CHANNELS.updateChanged, localize(update))
    }
  }

  if (Notification.isSupported()) {
    updates.onChange(updateNotices(join(app.getPath('userData'), 'update-notified.txt'), (version) => {
      const { language } = languageSetting.current
      announce(new Notification({
        title: translate(language, 'update.available', { version }),
        body: translate(language, 'update.available.body')
      }))
    }))
  }
  updates.onChange(sendUpdate)
  ipcMain.handle(CHANNELS.getLanguage, (event) => {
    requirePage(event)
    return languageSetting.current
  })
  ipcMain.handle(CHANNELS.setLanguage, (event, language: unknown) => {
    requirePage(event)
    if (isLanguage(language)) {
      languageSetting.set(language)
      setMenu(language)
      if (updates.update.state === 'failed') {
        // Its message on the screen is a text of this app.
        sendUpdate(updates.update)
      }
    }

    return languageSetting.current
  })
  ipcMain.handle(CHANNELS.getUpdate, (event) => {
    requirePage(event)
    return localize(updates.update)
  })
  ipcMain.handle(CHANNELS.checkForUpdate, async (event) => {
    requirePage(event)
    return localize(await updates.check())
  })
  ipcMain.handle(CHANNELS.installUpdate, async (event) => {
    requirePage(event)
    return localize(await updates.install())
  })
  ipcMain.handle(CHANNELS.cancelUpdate, (event) => {
    requirePage(event)
    return localize(updates.cancel())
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

function createDictation(): Dictation {
  return new Dictation({
    folder: join(app.getPath('userData'), 'dictation'),
    findEngine: () => findEngine(),
    pickModel,
    onProgress: (progress) => {
      if (origin !== null) {
        window?.webContents.send(CHANNELS.dictationProgress, progress)
      }
    }
  })
}

// The page never names a file. Only the user does, in the dialog of the system.
async function pickModel(): Promise<string | null> {
  if (!window) {
    return null
  }

  const { filePaths } = await dialog.showOpenDialog(window, {
    title: translate(languageSetting.current.language, 'dictation.pick'),
    properties: ['openFile'],
    filters: [{ name: 'whisper.cpp', extensions: ['bin'] }]
  })
  return filePaths[0] ?? null
}

function serveDictation(): void {
  ipcMain.handle(CHANNELS.getDictation, async (event) => {
    requirePage(event)
    const status = await dictation.status()
    return { ...status, help: dictationHelp(status, process.platform, languageSetting.current.language) }
  })
  ipcMain.handle(CHANNELS.importDictationModel, (event, checksum: unknown) => {
    requirePage(event)
    return dictation.importModel(checksum)
  })
  ipcMain.handle(CHANNELS.downloadDictationModel, (event) => {
    requirePage(event)
    return dictation.downloadModel()
  })
  ipcMain.handle(CHANNELS.openMicrophone, async (event): Promise<MicrophoneAccess> => {
    requirePage(event)
    if (!(await systemAllowsMicrophone(process.platform, systemPreferences))) {
      return 'denied'
    }

    // The page can be gone after the question of the system.
    requirePage(event)
    microphone.open()
    return 'ready'
  })
  ipcMain.handle(CHANNELS.transcribe, (event, audio: unknown, language: unknown) => {
    requirePage(event)
    return dictation.transcribe(audio, language)
  })
  ipcMain.handle(CHANNELS.cancelDictation, (event) => {
    requirePage(event)
    dictation.cancel()
  })

  let ending = false
  app.on('will-quit', (event) => {
    if (ending || !dictation.active) {
      return
    }

    // The sound must be gone from the disk first. When that takes too long, the next start removes it.
    ending = true
    event.preventDefault()
    void Promise.race([dictation.close(), delay(QUIT_LIMIT_MS)]).then(() => app.quit())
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
  setMenu(languageSetting.current.language)
  const updates = await createUpdates()
  serve(updates)
  serveDictation()
  await dictation.removeLeftovers()
  updates.start()
  app.on('activate', showWindow)
  showWindow()
}

app.enableSandbox()
app.setAppUserModelId(APP_ID)
useDataFolder()
languageSetting = new LanguageSetting(join(app.getPath('userData'), LANGUAGE_FILE), process.platform)
dictation = createDictation()
// Before any window: its preload script waits for this answer. There is no page to check yet, and the answer is no secret.
ipcMain.on(CHANNELS.initialLanguage, (event) => {
  event.returnValue = languageSetting.current
})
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
