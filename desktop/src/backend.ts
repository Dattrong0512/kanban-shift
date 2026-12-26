import { spawn } from 'node:child_process'
import { connect } from 'node:net'
import { createInterface } from 'node:readline'
import { setTimeout as delay } from 'node:timers/promises'
import { backendOrigin } from './navigation'
import { Problem } from './problem'

export const COMMAND_LIMIT_MS = 60_000
const MAX_LINE_LENGTH = 64 * 1024

// The backend program with arguments that always come first. In a packaged app there are none.
export interface BackendCommand {
  file: string
  args: string[]
}

export interface RunningBackend {
  url: string
  origin: string
  version: string
  pid: number
}

export type StopResult = { stopped: true } | { stopped: false; busy: string[] }

export async function startBackend(command: BackendCommand, desktopExe: string, limitMs = COMMAND_LIMIT_MS): Promise<RunningBackend> {
  return readStarted(await ask(command, ['--desktop', '--desktop-exe', desktopExe], limitMs))
}

// `terminalProtocol` is the one of the version that comes next. Running terminals only go on when it is their own.
export async function stopBackendWhenIdle(command: BackendCommand, terminalProtocol: number | null, limitMs = COMMAND_LIMIT_MS): Promise<StopResult> {
  return readStopped(await ask(command, ['--stop', '--when-idle', '--terminal-protocol', String(terminalProtocol ?? 0)], limitMs))
}

export function readStarted(answer: Record<string, unknown>): RunningBackend {
  failWhenNotOk(answer)
  const origin = backendOrigin(answer.url)
  if (origin === null) {
    throw new Problem('KanbanShift gave a wrong address.', 'Install KanbanShift again.')
  }

  return {
    url: answer.url as string,
    origin,
    version: typeof answer.version === 'string' ? answer.version : '',
    pid: typeof answer.pid === 'number' ? answer.pid : 0
  }
}

export function readStopped(answer: Record<string, unknown>): StopResult {
  failWhenNotOk(answer)
  if (answer.stopped === true) {
    return { stopped: true }
  }

  const busy = Array.isArray(answer.busy) ? answer.busy.filter((item): item is string => typeof item === 'string') : []
  return { stopped: false, busy }
}

// Null for a line that is not an answer, for example a warning of the system.
export function readAnswer(line: string): Record<string, unknown> | null {
  try {
    const value = JSON.parse(line) as unknown
    return typeof value === 'object' && value !== null && typeof (value as { ok?: unknown }).ok === 'boolean' ? (value as Record<string, unknown>) : null
  } catch {
    return null
  }
}

// Resolves when nothing answers at the address for `graceMs`. A restart of the backend is shorter than that.
export async function waitUntilGone(origin: string, signal: AbortSignal, everyMs = 2000, graceMs = 6000): Promise<void> {
  let missingSince: number | null = null
  for (;;) {
    await delay(missingSince === null ? everyMs : Math.min(everyMs, 500), undefined, { signal })
    if (await answers(origin)) {
      missingSince = null
      continue
    }

    missingSince ??= Date.now()
    if (Date.now() - missingSince >= graceMs) {
      return
    }
  }
}

function answers(origin: string): Promise<boolean> {
  const { hostname, port } = new URL(origin)
  return new Promise((resolve) => {
    const socket = connect({ host: hostname.replace(/^\[|\]$/g, ''), port: Number(port || 80), timeout: 2000 })
    const finish = (result: boolean) => {
      socket.destroy()
      resolve(result)
    }
    socket.once('connect', () => finish(true))
    socket.once('timeout', () => finish(false))
    socket.once('error', () => finish(false))
  })
}

// Runs the program until it writes its one line. It may go on in the background after that.
function ask(command: BackendCommand, args: string[], limitMs: number): Promise<Record<string, unknown>> {
  return new Promise((resolve, reject) => {
    const child = spawn(command.file, [...command.args, ...args], { stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true })
    const finish = (act: () => void) => {
      clearTimeout(timer)
      child.stdout.destroy()
      child.unref()
      act()
    }
    const timer = setTimeout(() => {
      child.kill()
      finish(() => reject(new Problem('KanbanShift did not answer in time.', 'Try again. If it happens again, restart the computer.')))
    }, limitMs)
    child.on('error', () => finish(() => reject(new Problem('KanbanShift could not be started.', 'Your security software may block it. Or install KanbanShift again.'))))
    // "close" comes after the last line was read.
    child.on('close', (code) => finish(() => reject(new Problem('KanbanShift stopped before it was ready.', `Try again. Exit code: ${code ?? 'none'}.`))))
    createInterface({ input: child.stdout }).on('line', (line) => {
      const answer = line.length <= MAX_LINE_LENGTH ? readAnswer(line) : null
      if (answer) {
        finish(() => resolve(answer))
      }
    })
  })
}

function failWhenNotOk(answer: Record<string, unknown>): void {
  if (answer.ok !== true) {
    throw new Problem(textOr(answer.message, 'KanbanShift could not start.'), textOr(answer.hint, 'Try again.'))
  }
}

function textOr(value: unknown, fallback: string): string {
  return typeof value === 'string' && value !== '' ? value : fallback
}
