import { app } from 'electron'
import { join } from 'node:path'
import type { BackendCommand } from './backend'
import { prepareRuntime } from './runtimeFiles'

// For development and tests only. A packaged app ignores both.
const COMMAND_VARIABLE = 'KANBANSHIFT_DESKTOP_BACKEND'
const DATA_VARIABLE = 'KANBANSHIFT_DESKTOP_DATA'

// Not the default "KanbanShift": on macOS the backend keeps its own data in a folder with that name, also with a "runtime" inside.
// On Windows the local folder, because the programs in it are large and must not follow a roaming profile.
export function useDataFolder(): void {
  const base = (process.platform === 'win32' && process.env.LOCALAPPDATA) || app.getPath('appData')
  const own = join(base, app.isPackaged ? 'KanbanShift Desktop' : 'KanbanShift Desktop (development)')
  app.setPath('userData', (!app.isPackaged && process.env[DATA_VARIABLE]) || own)
}

export function runtimeRoot(): string {
  return join(app.getPath('userData'), 'runtime')
}

// The backend program. A packaged app starts its copy, never the installed file itself.
export async function findBackend(): Promise<BackendCommand> {
  const command = process.env[COMMAND_VARIABLE]
  if (!app.isPackaged && command) {
    const [file, ...args] = JSON.parse(command) as string[]
    return { file, args }
  }

  const source = app.isPackaged ? process.resourcesPath : join(app.getAppPath(), 'resources', process.arch)
  const folder = await prepareRuntime({ source, root: runtimeRoot(), version: app.getVersion() })
  return { file: join(folder, 'backend', process.platform === 'win32' ? 'kanban-shift.exe' : 'kanban-shift'), args: [] }
}
