import { execFile } from 'node:child_process'
import { app } from 'electron'
import { autoUpdater } from 'electron-updater'
import { hasDeveloper, type Updater } from './updates'

// Null when this app is not an installed one.
export function findUpdater(): Updater | null {
  if (!app.isPackaged) {
    return null
  }

  autoUpdater.logger = null
  return autoUpdater as unknown as Updater
}

export const canReplaceItself = async (): Promise<boolean> => process.platform !== 'darwin' || (await isSigned())

function isSigned(): Promise<boolean> {
  return new Promise((resolve) => {
    execFile('/usr/bin/codesign', ['--display', '--verbose=2', process.execPath], (_error, _stdout, stderr) => resolve(hasDeveloper(stderr)))
  })
}
