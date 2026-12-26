import { createHash } from 'node:crypto'
import { constants, openSync, realpathSync, rmSync } from 'node:fs'
import { connect } from 'node:net'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { clientProof, createNonce, daemonProof, HANDSHAKE_TIMEOUT_MS, isValidNonce, proofMatches } from './auth'
import { errorCode } from './log'
import { encodeJson, FRAME_JSON, FrameDecoder, PROTOCOL_VERSION } from './protocol'
import { readState, type DaemonState } from './stateFile'

const OTHER_START_MS = 5000
const RETRY_MS = 50
// From the macOS <fcntl.h>; Node has no name for it.
const MACOS_O_EXLOCK = 0x20

// "unknown" is not "dead": something is there, but it does not prove that it is the daemon.
export type Presence = 'alive' | 'dead' | 'unknown'

// The name comes from the folder, so two daemons for one folder cannot both listen.
export function endpointFor(folder: string): string {
  if (process.platform !== 'win32') {
    return join(folder, 'daemon.sock')
  }

  const name = createHash('sha256').update(realpathSync.native(folder).toLowerCase(), 'utf8').digest('hex').slice(0, 16)
  return `\\\\.\\pipe\\kanbanshift-${name}`
}

export async function findDaemon(folder: string): Promise<Presence> {
  let state: DaemonState | null
  try {
    state = readState(folder)
  } catch {
    return 'unknown'
  }

  return state ? probe(state.endpoint, state.token) : 'dead'
}

// Another daemon holds the endpoint or the lock. It may still be starting, so its state file can be a moment late.
export async function waitForOther(folder: string): Promise<Presence> {
  const deadline = Date.now() + OTHER_START_MS
  for (;;) {
    if ((await findDaemon(folder)) === 'alive') {
      return 'alive'
    }

    if (Date.now() >= deadline) {
      return 'unknown'
    }

    await delay(RETRY_MS)
  }
}

// macOS keeps the socket file of a dead daemon, so it must be removed before listening. The lock makes sure that nobody removes
// the socket of a daemon that just started. The system releases it when this process ends. On Windows the pipe name is the lock.
export function lockFolder(folder: string): boolean {
  if (process.platform !== 'darwin') {
    return true
  }

  try {
    openSync(join(folder, 'daemon.lock'), constants.O_RDWR | constants.O_CREAT | constants.O_NONBLOCK | MACOS_O_EXLOCK, 0o600)
  } catch (error) {
    if (errorCode(error) === 'EAGAIN' || errorCode(error) === 'EWOULDBLOCK') {
      return false
    }

    throw error
  }

  rmSync(endpointFor(folder), { force: true })
  return true
}

export function probe(endpoint: string, token: string): Promise<Presence> {
  return new Promise((resolve) => {
    const socket = connect(endpoint)
    const decoder = new FrameDecoder()
    const nonce = createNonce()
    const finish = (presence: Presence) => {
      clearTimeout(timer)
      socket.destroy()
      resolve(presence)
    }
    const timer = setTimeout(() => finish('unknown'), HANDSHAKE_TIMEOUT_MS)
    socket.on('connect', () => socket.write(encodeJson({ hello: { protocol: PROTOCOL_VERSION, nonce } })))
    socket.on('error', (error) => finish(['ENOENT', 'ECONNREFUSED'].includes(errorCode(error)) ? 'dead' : 'unknown'))
    socket.on('close', () => finish('unknown'))
    socket.on('data', (chunk) => {
      try {
        for (const frame of decoder.push(chunk)) {
          const message = (frame.type === FRAME_JSON ? frame.message : null) as { hello?: Record<string, unknown>; ready?: unknown } | null
          if (message?.ready === true) {
            finish('alive')
            return
          }

          const hello = message?.hello
          if (!isValidNonce(hello?.nonce) || !proofMatches(daemonProof(token, nonce, hello.nonce), hello.proof)) {
            finish('unknown')
            return
          }

          socket.write(encodeJson({ auth: clientProof(token, nonce, hello.nonce) }))
        }
      } catch {
        finish('unknown')
      }
    })
  })
}
