import type { Socket } from 'node:net'
import * as pty from 'node-pty'
import type { ConsoleHosts } from './consoleHosts'
import { LAST_OUTPUT_MS, toExitCode, type Program, type ProgramEvents, type ProgramSpec } from './program'

// macOS: the output counts as complete when nothing came for this long after the exit.
const QUIET_MS = 200

// The parts of node-pty 1.1.0 on Windows that have no public way. The version is pinned and the tests cover each use.
interface WindowsAgent {
  _inSocket?: NodeJS.EventEmitter & { destroy(): void }
  _conoutSocketWorker?: { dispose(): void; _worker?: NodeJS.EventEmitter }
  _$onProcessExit?: (code: number) => void
  _cleanUpProcess?: () => void
}

export function startPty(spec: ProgramSpec, events: ProgramEvents, hosts: ConsoleHosts | null): Program {
  const startedAfter = Date.now()
  let terminal: pty.IPty
  try {
    terminal = pty.spawn(spec.file, argumentsOf(spec.args), {
      name: spec.env.TERM,
      cols: spec.cols,
      rows: spec.rows,
      cwd: spec.cwd,
      env: spec.env,
      encoding: null
    })
  } catch (error) {
    hosts?.track({ from: startedAfter, to: Date.now(), living: false })
    throw error
  }

  const host = hosts?.track({ from: startedAfter, to: Date.now(), living: true })
  const agent = (terminal as unknown as { _agent?: WindowsAgent })._agent
  if (agent) {
    watchWindowsExit(agent, () => events.ending())
  } else {
    keepLastOutput((terminal as unknown as { _socket: Socket })._socket, () => events.ending())
  }

  // On Windows node-pty always gives whole UTF-8 characters as text, on macOS the raw bytes.
  terminal.onData((data: string | Buffer) => {
    events.output(typeof data === 'string' ? Buffer.from(data, 'utf8') : data)
  })
  terminal.onExit(({ exitCode, signal }) => {
    if (agent) {
      closeWindowsConsole(agent)
    }

    if (host) {
      hosts?.ended(host)
    }

    events.exited(signal ? 128 + signal : toExitCode(exitCode))
  })

  return {
    pid: terminal.pid,
    write: (data) => terminal.write(data),
    resize: (cols, rows) => terminal.resize(cols, rows),
    pause: () => terminal.pause(),
    resume: () => terminal.resume()
  }
}

// node-pty does not quote the program when the arguments are an empty text.
function argumentsOf(args: string[] | string): string[] | string {
  return args === '' ? [] : args
}

// node-pty closes the output one second after the last data that follows the exit. Without this a paused terminal would lose
// what is still in the pipe, and a background process that goes on writing would hide the exit for ever.
function watchWindowsExit(agent: WindowsAgent, ending: () => void): void {
  agent._inSocket?.on('error', ignore)
  agent._conoutSocketWorker?._worker?.on('error', ignore)
  const original = agent._$onProcessExit
  if (!original) {
    return
  }

  agent._$onProcessExit = (code) => {
    ending()
    original.call(agent, code)
    setTimeout(() => agent._cleanUpProcess?.(), LAST_OUTPUT_MS).unref()
  }
}

// On macOS node-pty destroys the output 200 ms after the exit. A paused terminal would lose what it had not given out yet.
function keepLastOutput(socket: Socket, ending: () => void): void {
  const destroy = socket.destroy.bind(socket)
  let waiting = false
  socket.destroy = (error) => {
    if (error || socket.readableEnded) {
      return destroy(error)
    }

    if (!waiting) {
      waiting = true
      let quiet = setTimeout(destroy, QUIET_MS)
      // A background program that goes on writing must not hide the exit for ever.
      const limit = setTimeout(destroy, LAST_OUTPUT_MS)
      socket.on('data', () => {
        clearTimeout(quiet)
        quiet = setTimeout(destroy, QUIET_MS)
      })
      socket.once('close', () => {
        clearTimeout(quiet)
        clearTimeout(limit)
      })
      ending()
    }

    return socket
  }
}

// Closing both ends ends the programs that are still in the console, and the thread that node-pty started for it.
// The public kill() is not used: it starts a helper with a visible error, and it can block while output waits.
function closeWindowsConsole(agent: WindowsAgent): void {
  agent._inSocket?.destroy()
  agent._conoutSocketWorker?.dispose()
}

function ignore(): void {
  // The other end of the pipe is gone. The exit is reported on its own way.
}
