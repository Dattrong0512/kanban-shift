import { app, BrowserWindow, Menu, nativeTheme, screen, shell, type MediaAccessPermissionRequest, type WebContents } from 'electron'
import { join } from 'node:path'
import { VERSION_ARGUMENT, type Language } from './contract'
import { readAction, type PageAction } from './errorPage'
import { menuTemplate } from './menu'
import type { MediaRequest } from './microphone'
import { decideNavigation, decideNewWindow, isPermissionAllowed, type Decision } from './navigation'
import { MIN_SIZE, readWindowState, writeWindowState } from './windowState'

export interface WindowHooks {
  // The address that the window may show. Null while no backend is known.
  origin(): string | null
  action(action: PageAction): void
  // The page could not be shown or crashed.
  broken(): void
  // Another page took its place, also the same one after a reload.
  replaced(): void
  allowsMicrophone(request: MediaRequest): boolean
}

// The packaged app has the icon in its program file.
const icon = app.isPackaged ? {} : { icon: join(import.meta.dirname, '..', '..', 'backend', 'KanbanShift', 'Assets', 'kanbanshift.ico') }

export function openWindow(hooks: WindowHooks): BrowserWindow {
  const stateFile = join(app.getPath('userData'), 'window.json')
  const state = readWindowState(stateFile, screen.getAllDisplays().map((display) => display.workArea))
  const window = new BrowserWindow({
    ...state.bounds,
    minWidth: MIN_SIZE.width,
    minHeight: MIN_SIZE.height,
    title: 'KanbanShift',
    ...icon,
    backgroundColor: nativeTheme.shouldUseDarkColors ? '#0C0D12' : '#FAF9FD',
    webPreferences: {
      preload: join(import.meta.dirname, 'preload.cjs'),
      additionalArguments: [`${VERSION_ARGUMENT}${app.getVersion()}`],
      contextIsolation: true,
      sandbox: true,
      nodeIntegration: false,
      webSecurity: true,
      webviewTag: false,
      devTools: !app.isPackaged
    }
  })
  if (state.maximized) {
    window.maximize()
  }

  window.on('close', () => writeWindowState(stateFile, { bounds: window.getNormalBounds(), maximized: window.isMaximized() }))
  guardPage(window, hooks)
  guardPermissions(window.webContents, hooks)
  return window
}

function guardPage(window: BrowserWindow, hooks: WindowHooks): void {
  const page = window.webContents
  const guard = (event: { url: string; isMainFrame: boolean; preventDefault(): void }) => {
    const action = hooks.origin() === null ? readAction(event.url) : null
    const decision = decideNavigation(event.url, hooks.origin())
    // A different document on the same origin can still replace the workspace.
    if (decision === 'allow' && (!event.isMainFrame || URL.parse(page.getURL())?.pathname === new URL(event.url).pathname)) {
      return
    }

    event.preventDefault()
    if (action) {
      hooks.action(action)
    } else if (event.isMainFrame) {
      openOutside(decision, event.url)
    }
  }
  page.on('will-frame-navigate', guard)
  page.on('will-redirect', guard)
  page.on('will-attach-webview', (event) => event.preventDefault())
  page.setWindowOpenHandler(({ url }) => {
    const decision = decideNewWindow(url, hooks.origin())
    if (decision === 'allow') {
      // It has no preload script, so the file in it cannot use the interface of the page.
      return { action: 'allow', overrideBrowserWindowOptions: { title: 'KanbanShift', ...icon, autoHideMenuBar: true, webPreferences: { preload: undefined, additionalArguments: [] } } }
    }

    openOutside(decision, url)
    return { action: 'deny' }
  })
  // The title bar follows the page. The page names no color while it follows the system.
  page.on('did-change-theme-color', (_event, color) => {
    nativeTheme.themeSource = color === null ? 'system' : isDark(color) ? 'dark' : 'light'
  })
  page.on('did-create-window', (child) => guardFile(child, hooks))
  page.on('did-navigate', () => hooks.replaced())
  page.on('did-fail-load', (_event, code, _text, _url, isMainFrame) => {
    // -3 is a load that something newer replaced.
    if (isMainFrame && code !== -3) {
      hooks.broken()
    }
  })
  page.on('render-process-gone', (_event, { reason }) => {
    if (reason !== 'clean-exit') {
      hooks.broken()
    }
  })
}

const isDark = (color: string): boolean => parseInt(color.slice(1, 3), 16) < 128

// The window of a file shows only files of the backend. Its own first load comes through here too.
function guardFile(window: BrowserWindow, hooks: WindowHooks): void {
  const page = window.webContents
  const guard = (event: { url: string; preventDefault(): void }) => {
    if (decideNewWindow(event.url, hooks.origin()) === 'allow') {
      return
    }

    event.preventDefault()
    openOutside(decideNavigation(event.url, hooks.origin()), event.url)
  }
  page.on('will-frame-navigate', guard)
  page.on('will-redirect', guard)
  page.setWindowOpenHandler(({ url }) => {
    openOutside(decideNavigation(url, hooks.origin()), url)
    return { action: 'deny' }
  })
}

function guardPermissions(own: WebContents, hooks: WindowHooks): void {
  const { session } = own
  session.setPermissionRequestHandler((page, permission, answer, details) => {
    const { mediaTypes, securityOrigin } = details as MediaAccessPermissionRequest
    const { isMainFrame, requestingUrl } = details
    const microphone = hooks.allowsMicrophone({ permission, ownPage: page === own, isMainFrame, requestingUrl, securityOrigin, mediaTypes })
    answer(microphone || isPermissionAllowed(permission, requestingUrl, hooks.origin()))
  })
  session.setPermissionCheckHandler((page, permission, requestingOrigin, { isMainFrame, requestingUrl, securityOrigin, mediaType }) => {
    const mediaTypes = mediaType === undefined ? undefined : [mediaType]
    return (
      hooks.allowsMicrophone({ permission, ownPage: page === own, isMainFrame, requestingUrl: requestingUrl ?? requestingOrigin, securityOrigin, mediaTypes }) ||
      isPermissionAllowed(permission, requestingOrigin, hooks.origin())
    )
  })
  session.setDevicePermissionHandler(() => false)
}

function openOutside(decision: Decision, url: string): void {
  if (decision === 'external') {
    shell.openExternal(url).catch(() => {
      // There is no browser. Nothing else can be done with the link.
    })
  }
}

export function bringToFront(window: BrowserWindow): void {
  if (window.isMinimized()) {
    window.restore()
  }

  window.show()
  window.focus()
}

export function setMenu(language: Language): void {
  Menu.setApplicationMenu(Menu.buildFromTemplate(menuTemplate({ mac: process.platform === 'darwin', packaged: app.isPackaged, language })))
}
