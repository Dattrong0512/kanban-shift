import { randomBytes } from 'node:crypto'
import { readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { errorCode } from './log'

const RENAME_TRIES = 40
const RENAME_WAIT_MS = 50

export interface DaemonState {
  protocol: number
  version: string
  pid: number
  startedAt: number
  endpoint: string
  token: string
}

export function statePath(folder: string): string {
  return join(folder, 'daemon.json')
}

// Null when there is no file. A file that cannot be read or understood is an error: that is not the same as "no daemon".
export function readState(folder: string): DaemonState | null {
  let text: string
  try {
    text = readFileSync(statePath(folder), 'utf8')
  } catch (error) {
    if (errorCode(error) === 'ENOENT') {
      return null
    }

    throw error
  }

  const state = JSON.parse(text) as Partial<DaemonState> | null
  if (typeof state?.endpoint !== 'string' || typeof state.token !== 'string') {
    throw new Error('unknown state file')
  }

  return state as DaemonState
}

// A reader sees the old file or the new one, never half of it.
export async function writeState(folder: string, state: DaemonState): Promise<void> {
  const temporary = join(folder, `daemon.${randomBytes(4).toString('hex')}.tmp`)
  writeFileSync(temporary, JSON.stringify(state), { mode: 0o600 })
  try {
    await renameOver(temporary, statePath(folder))
  } catch (error) {
    rmSync(temporary, { force: true })
    throw error
  }
}

// Only its own file: another daemon may already have written a new one.
export function removeState(folder: string, token: string): void {
  try {
    if (readState(folder)?.token === token) {
      rmSync(statePath(folder), { force: true })
    }
  } catch {
    // The next daemon finds the endpoint dead and goes on.
  }
}

// On Windows a rename fails while another program has the old file open.
async function renameOver(from: string, to: string): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    try {
      renameSync(from, to)
      return
    } catch (error) {
      if (attempt >= RENAME_TRIES || !['EPERM', 'EACCES', 'EBUSY'].includes(errorCode(error))) {
        throw error
      }
    }

    await delay(RENAME_WAIT_MS)
  }
}
