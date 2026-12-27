import { readFileSync, writeFileSync } from 'node:fs'
import { UPDATE_MODES, type DesktopUpdate, type UpdateMode } from './contract'

export const isUpdateMode = (value: unknown): value is UpdateMode => (UPDATE_MODES as readonly unknown[]).includes(value)

export function readUpdateMode(file: string): UpdateMode {
  try {
    const { mode } = JSON.parse(readFileSync(file, 'utf8')) as { mode?: unknown }
    return isUpdateMode(mode) ? mode : 'check'
  } catch {
    return 'check'
  }
}

export function writeUpdateMode(file: string, mode: UpdateMode): void {
  try {
    writeFileSync(file, JSON.stringify({ mode }))
  } catch {
    // The mode counts until the app ends.
  }
}

/** Announce a release once, even after the app restarts or an install is postponed. */
export function updateNotices(file: string, announceVersion: (version: string) => void): (update: DesktopUpdate) => void {
  let lastVersion: string | undefined
  try {
    lastVersion = readFileSync(file, 'utf8').trim()
  } catch {
    // First check or storage unavailable.
  }

  return (update) => {
    if (update.state !== 'available' || update.version === lastVersion) {
      return
    }

    announceVersion(update.version)
    lastVersion = update.version
    try {
      writeFileSync(file, update.version)
    } catch {
      // The version is still remembered until the app exits.
    }
  }
}
