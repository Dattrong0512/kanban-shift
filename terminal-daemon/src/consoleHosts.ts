import { join } from 'node:path'
import { errorCode, type Log } from './log'
import { run, windowsTool } from './killTree'

const SWEEP_DELAY_MS = 30_000
// The start time of a process comes from a clock that moves in steps of up to 16 ms.
const CLOCK_STEP_MS = 20

export interface HostWindow {
  // The console host was started between these two times (Unix ms).
  from: number
  to: number
  living: boolean
}

export interface HostProcess {
  pid: number
  startedAt: number
}

// node-pty never closes the pseudo console of a program that ended by itself, so its conhost.exe stays until the daemon exits.
// The daemon can live for weeks. This ends those hosts. A host is matched by its start time: the daemon starts one console at a
// time, and anything that could belong to a living session is left alone.
export class ConsoleHosts {
  private readonly windows = new Set<HostWindow>()
  private timer: NodeJS.Timeout | null = null

  constructor(
    private readonly log: Log,
    private readonly delayMs = SWEEP_DELAY_MS
  ) {}

  track(window: HostWindow): HostWindow {
    this.windows.add(window)
    if (!window.living) {
      this.plan()
    }

    return window
  }

  ended(window: HostWindow): void {
    window.living = false
    this.plan()
  }

  private plan(): void {
    this.timer ??= setTimeout(() => {
      this.timer = null
      this.sweep().catch((error: unknown) => this.log.write('sweep_failed', { code: errorCode(error) }))
    }, this.delayMs).unref()
  }

  private async sweep(): Promise<void> {
    const ended = [...this.windows].filter((window) => !window.living)
    const hosts = await listHosts()
    if (hosts === null) {
      this.log.write('sweep_failed', { code: 'no_list' })
      return
    }

    for (const pid of leftBehind(hosts, ended, [...this.windows].filter((window) => window.living))) {
      try {
        process.kill(pid)
      } catch {
        // Already gone.
      }
    }

    for (const window of ended) {
      this.windows.delete(window)
    }
  }
}

export function leftBehind(hosts: HostProcess[], ended: HostWindow[], living: HostWindow[]): number[] {
  const within = (host: HostProcess, window: HostWindow, margin: number) =>
    host.startedAt >= window.from - margin && host.startedAt <= window.to + margin
  return hosts
    .filter((host) => ended.some((window) => within(host, window, CLOCK_STEP_MS)))
    .filter((host) => !living.some((window) => within(host, window, 2 * CLOCK_STEP_MS)))
    .map((host) => host.pid)
}

// The daemon keeps a handle to each of its console hosts, so Windows cannot give their numbers to other processes meanwhile.
async function listHosts(): Promise<HostProcess[] | null> {
  const script =
    `Get-CimInstance Win32_Process -Filter "Name='conhost.exe' AND ParentProcessId=${process.pid}" | ` +
    `ForEach-Object { "$($_.ProcessId) $(([DateTimeOffset]$_.CreationDate).ToUnixTimeMilliseconds())" }; 'done'`
  const text = await run(windowsTool(join('WindowsPowerShell', 'v1.0', 'powershell.exe')), ['-NoProfile', '-NonInteractive', '-Command', script])
  const lines = text.split(/\r?\n/).filter((line) => line !== '')
  if (lines.pop() !== 'done') {
    return null
  }

  return lines
    .map((line) => line.split(' ').map(Number))
    .filter(([pid, startedAt]) => pid > 0 && startedAt > 0)
    .map(([pid, startedAt]) => ({ pid, startedAt }))
}
