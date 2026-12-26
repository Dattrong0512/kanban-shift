import { execFile } from 'node:child_process'
import { app } from 'electron'
import { autoUpdater } from 'electron-updater'
import { hasDeveloper, type Updater } from './updates'

// Null when this app cannot replace itself: in development, and on macOS without a signature of a known developer.
export async function findUpdater(): Promise<Updater | null> {
  if (!app.isPackaged || (process.platform === 'darwin' && !(await isSigned()))) {
    return null
  }

  autoUpdater.logger = null
  return autoUpdater as unknown as Updater
}

function isSigned(): Promise<boolean> {
  return new Promise((resolve) => {
    execFile('/usr/bin/codesign', ['--display', '--verbose=2', process.execPath], (_error, _stdout, stderr) => resolve(hasDeveloper(stderr)))
  })
}
