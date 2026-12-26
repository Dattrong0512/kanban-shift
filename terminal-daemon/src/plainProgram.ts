import { spawn, type ChildProcessWithoutNullStreams } from 'node:child_process'
import { constants } from 'node:os'
import { LAST_OUTPUT_MS, toExitCode, type Program, type ProgramEvents, type ProgramSpec } from './program'

const WINDOWS = process.platform === 'win32'

// A program without a terminal: stdout and stderr are its output, stdin is its input.
export function startPlain(spec: ProgramSpec, events: ProgramEvents): Program {
  const child = spawnChild(spec)
  // A program that does not exist is reported here a little later, but it has no pid now.
  child.on('error', ignore)
  if (child.pid === undefined) {
    throw new Error('not started')
  }

  child.stdin.on('error', ignore)
  for (const stream of [child.stdout, child.stderr]) {
    stream.on('error', ignore)
    stream.on('data', (data: Buffer) => events.output(data))
  }

  child.on('exit', () => {
    events.ending()
    // A background process can keep the pipes open for ever.
    const limit = setTimeout(() => {
      child.stdout.destroy()
      child.stderr.destroy()
    }, LAST_OUTPUT_MS)
    child.once('close', () => clearTimeout(limit))
  })
  child.on('close', (code, signal) => {
    events.exited(signal ? 128 + (constants.signals[signal] ?? 0) : toExitCode(code))
  })

  return {
    pid: child.pid,
    write: (data) => void child.stdin.write(data),
    resize: ignore,
    pause: () => {
      child.stdout.pause()
      child.stderr.pause()
    },
    resume: () => {
      child.stdout.resume()
      child.stderr.resume()
    }
  }
}

function spawnChild(spec: ProgramSpec): ChildProcessWithoutNullStreams {
  const options = {
    cwd: spec.cwd,
    env: spec.env,
    windowsHide: true,
    // Its own process group on macOS, so that the whole group can be ended.
    detached: !WINDOWS
  }
  if (typeof spec.args === 'string') {
    // Node does not quote the program itself when the arguments are verbatim.
    return spawn(spec.file, [spec.args], { ...options, argv0: `"${spec.file}"`, windowsVerbatimArguments: true })
  }

  return spawn(spec.file, spec.args, options)
}

function ignore(): void {
  // The program is gone. Its exit is reported on its own way.
}
