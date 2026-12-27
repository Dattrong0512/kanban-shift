import { app, BrowserWindow, Menu, nativeTheme, screen, shell, type MenuItemConstructorOptions, type Session } from 'electron'
import { join } from 'node:path'
import { VERSION_ARGUMENT } from './contract'
import { readAction, type PageAction } from './errorPage'
import { decideNavigation, decideNewWindow, isPermissionAllowed, type Decision } from './navigation'
import { MIN_SIZE, readWindowState, writeWindowState } from './windowState'

export interface WindowHooks {
  // The address that the window may show. Null while no backend is known.
  origin(): string | null
  action(action: PageAction): void
  // The page could not be shown or crashed.
  broken(): void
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
  guardPermissions(window.webContents.session, hooks)
  return window
}

function guardPage(window: BrowserWindow, hooks: WindowHooks): void {
  const page = window.webContents
  const guard = (event: { url: string; isMainFrame: boolean; preventDefault(): void }) => {
    const action = hooks.origin() === null ? readAction(event.url) : null
    const decision = decideNavigation(event.url, hooks.origin())
    if (decision === 'allow') {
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

function guardPermissions(session: Session, hooks: WindowHooks): void {
  session.setPermissionRequestHandler((_page, permission, answer, details) => {
    answer(isPermissionAllowed(permission, details.requestingUrl, hooks.origin()))
  })
  session.setPermissionCheckHandler((_page, permission, requestingOrigin) => isPermissionAllowed(permission, requestingOrigin, hooks.origin()))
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

// The menu stays out of sight on Windows, but its shortcuts work. Ctrl+R and Ctrl+W are not among them: they belong to the terminal.
export function setMenu(): void {
  const mac = process.platform === 'darwin'
  const view: MenuItemConstructorOptions[] = [
    { role: 'reload', accelerator: mac ? 'Cmd+R' : 'F5' },
    { type: 'separator' },
    { role: 'resetZoom' },
    { role: 'zoomIn' },
    { role: 'zoomOut' },
    { type: 'separator' },
    { role: 'togglefullscreen' }
  ]
  if (!app.isPackaged) {
    view.push({ type: 'separator' }, { role: 'toggleDevTools' })
  }

  const template: MenuItemConstructorOptions[] = mac
    ? [{ role: 'appMenu' }, { role: 'editMenu' }, { label: 'View', submenu: view }, { role: 'windowMenu' }]
    : [{ label: 'View', submenu: view }]
  Menu.setApplicationMenu(Menu.buildFromTemplate(template))
}
