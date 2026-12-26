import { execFile } from 'node:child_process'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

const COMMAND_TIMEOUT_MS = 10_000
const END_LIMIT_MS = 2_000
const END_CHECK_MS = 10

// Ends a process and everything it started. Resolves when its children are gone; the exit of the process itself comes from the program.
export async function killTree(pid: number): Promise<void> {
  if (process.platform === 'win32') {
    await run(windowsTool('taskkill.exe'), ['/pid', String(pid), '/t', '/f'])
    return
  }

  // An interactive shell gives each job its own process group, so the group of the shell alone is not enough.
  const table = await run('/bin/ps', ['-A', '-o', 'pid=,ppid='])
  const children = descendants(table, pid)
  for (const target of [...children, pid]) {
    signal(target)
  }

  signal(-pid)

  // The system ends and removes them a moment later. Until then they could still write in the workspace.
  const deadline = Date.now() + END_LIMIT_MS
  while (children.some(exists) && Date.now() < deadline) {
    await delay(END_CHECK_MS)
  }
}

export function windowsTool(name: string): string {
  return join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', name)
}

// Runs a system tool without a window. An error gives the output so far.
export function run(file: string, args: string[]): Promise<string> {
  return new Promise((resolve) => {
    try {
      execFile(file, args, { windowsHide: true, timeout: COMMAND_TIMEOUT_MS, maxBuffer: 8 * 1024 * 1024 }, (_error, stdout) => resolve(stdout))
    } catch {
      resolve('')
    }
  })
}

// `table` has one "pid parent" pair on each line.
export function descendants(table: string, root: number): number[] {
  const children = new Map<number, number[]>()
  for (const line of table.split('\n')) {
    const [pid, parent] = line.trim().split(/\s+/).map(Number)
    if (!Number.isInteger(pid) || !Number.isInteger(parent) || pid === parent) {
      continue
    }

    children.set(parent, [...(children.get(parent) ?? []), pid])
  }

  const found = new Set<number>()
  const open = [root]
  while (open.length > 0) {
    for (const child of children.get(open.pop()!) ?? []) {
      if (child !== root && !found.has(child)) {
        found.add(child)
        open.push(child)
      }
    }
  }

  return [...found]
}

function signal(target: number): void {
  try {
    process.kill(target, 'SIGKILL')
  } catch {
    // Already gone.
  }
}

function exists(pid: number): boolean {
  try {
    process.kill(pid, 0)
    return true
  } catch {
    return false
  }
}
