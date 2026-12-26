import { mkdirSync, rmSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { parseArgs } from 'node:util'
import { createToken } from './auth'
import { ConsoleHosts } from './consoleHosts'
import { errorCode, Log } from './log'
import { PROTOCOL_VERSION } from './protocol'
import { DaemonServer } from './server'
import { endpointFor, findDaemon, lockFolder, waitForOther, type Presence } from './singleInstance'
import { removeState, writeState } from './stateFile'

// Set by build.mjs.
declare const DAEMON_VERSION: string

const EXIT_FAILED = 1
const EXIT_USAGE = 2
const EXIT_ALREADY_RUNS = 3
const EXIT_CANNOT_TELL = 4

const IDLE_MS = 60_000
// Shorter times for the tests.
const IDLE_VARIABLE = 'KANBANSHIFT_DAEMON_IDLE_MS'
const SWEEP_VARIABLE = 'KANBANSHIFT_DAEMON_SWEEP_MS'

async function main(): Promise<void> {
  const folder = stateFolder()
  if (folder === null) {
    process.stderr.write('Usage: node daemon.cjs --state <folder>\n')
    process.exit(EXIT_USAGE)
  }

  mkdirSync(folder, { recursive: true, mode: 0o700 })
  const log = new Log(join(folder, 'daemon.log'))
  // One broken session must never end the terminals of the others.
  process.on('uncaughtException', (error) => log.write('unexpected_error', { code: errorCode(error) }))
  process.on('unhandledRejection', (error) => log.write('unexpected_error', { code: errorCode(error) }))
  try {
    await run(folder, log)
  } catch (error) {
    log.write('not_started', { code: errorCode(error) })
    process.exit(EXIT_FAILED)
  }
}

async function run(folder: string, log: Log): Promise<void> {
  leaveUnlessDead(await findDaemon(folder), log)
  if (!lockFolder(folder)) {
    leaveUnlessDead(await waitForOther(folder), log)
  }

  const token = createToken()
  const endpoint = endpointFor(folder)
  const server = new DaemonServer({
    token,
    version: DAEMON_VERSION,
    log,
    hosts: process.platform === 'win32' ? new ConsoleHosts(log, readTime(SWEEP_VARIABLE)) : null,
    idleMs: readTime(IDLE_VARIABLE) ?? IDLE_MS,
    onStop: () => {
      removeState(folder, token)
      if (process.platform !== 'win32') {
        rmSync(endpoint, { force: true })
      }

      log.write('stopped')
      process.exit(0)
    }
  })
  try {
    // The socket on macOS must be private from its first moment. The programs of the user keep the normal mask.
    const mask = process.umask(0o077)
    const listening = server.listen(endpoint)
    process.umask(mask)
    await listening
  } catch (error) {
    if (errorCode(error) !== 'EADDRINUSE') {
      throw error
    }

    leaveUnlessDead(await waitForOther(folder), log)
  }

  await writeState(folder, { protocol: PROTOCOL_VERSION, version: DAEMON_VERSION, pid: process.pid, startedAt: Date.now(), endpoint, token })
  log.write('started', { pid: process.pid, version: DAEMON_VERSION })
  process.on('SIGHUP', () => log.write('hangup'))
  for (const signal of ['SIGTERM', 'SIGINT'] as const) {
    process.on(signal, () => void server.stop())
  }
}

function leaveUnlessDead(presence: Presence, log: Log): void {
  if (presence === 'dead') {
    return
  }

  const code = presence === 'alive' ? EXIT_ALREADY_RUNS : EXIT_CANNOT_TELL
  log.write('left', { code })
  process.exit(code)
}

function stateFolder(): string | null {
  try {
    const { state } = parseArgs({ options: { state: { type: 'string' } } }).values
    return state ? resolve(state) : null
  } catch {
    return null
  }
}

function readTime(variable: string): number | undefined {
  const value = Number(process.env[variable])
  return value > 0 ? value : undefined
}

void main()
