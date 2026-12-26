import type { ConsoleHosts } from './consoleHosts'
import { incompleteTail } from './incompleteTail'
import { killTree } from './killTree'
import { startPlain } from './plainProgram'
import type { Program, ProgramEvents, ProgramSpec } from './program'
import { RequestError } from './protocol'
import { startPty } from './ptyProgram'
import { RingBuffer } from './ringBuffer'
import { Screen, type Snapshot } from './screen'

export const KEPT_BYTES = 2 * 1024 * 1024
// The screen may lag behind the output by this much. Less than the ring keeps, so the bytes after a snapshot are always there.
const MAX_SCREEN_LAG = 1024 * 1024
const MAX_OUTPUT_FRAME = 256 * 1024
const TAIL_BYTES = 64 * 1024
const KILL_TIMEOUT_MS = 15_000

export type SessionKind = 'pty' | 'process'

export interface SessionSpec extends ProgramSpec {
  sessionId: string
  kind: SessionKind
  owner: string | null
  meta: string | null
}

export interface SessionInfo {
  sessionId: string
  kind: SessionKind
  pid: number
  startedAt: number
  cols: number
  rows: number
  endOffset: number
  exitCode: number | null
  exited: boolean
  owner: string | null
  meta: string | null
}

// A client that follows the output.
export interface Viewer {
  // True while it has too much unsent data.
  readonly congested: boolean
  output(sessionId: string, offset: number, data: Buffer): void
  exited(sessionId: string, exitCode: number | null, endOffset: number): void
}

export interface Attachment {
  startOffset: number
  endOffset: number
  truncated: boolean
  snapshot?: string
}

export class Session {
  readonly startedAt = Date.now()
  meta: string | null
  private readonly ring = new RingBuffer(KEPT_BYTES)
  private readonly screen: Screen | null
  private readonly program: Program
  private readonly viewers = new Set<Viewer>()
  private readonly ended = Promise.withResolvers<void>()
  private cols: number
  private rows: number
  private exitCode: number | null = null
  private isExited = false
  // The main process is gone or will be ended: what is left is small and must come out.
  private ending = false
  private mainEnded = false
  private paused = false
  private killing: Promise<void> | null = null

  constructor(
    private readonly spec: SessionSpec,
    hosts: ConsoleHosts | null,
    private readonly onExit: (session: Session) => void
  ) {
    this.meta = spec.meta
    this.cols = spec.cols
    this.rows = spec.rows
    const events: ProgramEvents = {
      output: (data) => this.receive(data),
      ending: () => {
        this.mainEnded = true
        this.letFlow()
      },
      exited: (exitCode) => this.finish(exitCode)
    }
    this.program = spec.kind === 'pty' ? startPty(spec, events, hosts) : startPlain(spec, events)
    // The output of a plain program is data, not a screen.
    this.screen = spec.kind === 'pty' ? new Screen(spec.cols, spec.rows) : null
  }

  get id(): string {
    return this.spec.sessionId
  }

  get owner(): string | null {
    return this.spec.owner
  }

  get exited(): boolean {
    return this.isExited
  }

  get info(): SessionInfo {
    return {
      sessionId: this.id,
      kind: this.spec.kind,
      pid: this.program.pid,
      startedAt: this.startedAt,
      cols: this.cols,
      rows: this.rows,
      endOffset: this.ring.endOffset,
      exitCode: this.exitCode,
      exited: this.isExited,
      owner: this.owner,
      meta: this.meta
    }
  }

  write(data: Buffer): void {
    if (!this.isExited && !this.ending) {
      this.program.write(data)
    }
  }

  resize(cols: number, rows: number): void {
    if (this.isExited || this.ending || (cols === this.cols && rows === this.rows)) {
      return
    }

    this.program.resize(cols, rows)
    this.cols = cols
    this.rows = rows
    this.screen?.resize(cols, rows)
  }

  // Finds where the client goes on. `follow` must be called in the same turn as this resolves.
  async locate(afterOffset: number): Promise<Attachment> {
    if (afterOffset > this.ring.endOffset) {
      throw new RequestError('invalid', 'The offset is after the end of the output.')
    }

    if (afterOffset >= this.ring.startOffset) {
      return { startOffset: afterOffset, endOffset: this.ring.endOffset, truncated: false }
    }

    if (!this.screen) {
      return { startOffset: this.ring.startOffset, endOffset: this.ring.endOffset, truncated: true }
    }

    const { data, offset } = await this.screen.snapshot()
    return { startOffset: this.afterSnapshot(offset), endOffset: this.ring.endOffset, truncated: true, snapshot: data }
  }

  // Sends the kept output from `startOffset`, then everything new, then the exit.
  follow(viewer: Viewer, startOffset: number): void {
    const kept = this.ring.read(startOffset) ?? Buffer.alloc(0)
    this.send(viewer, startOffset, kept)
    if (this.isExited) {
      viewer.exited(this.id, this.exitCode, this.ring.endOffset)
      return
    }

    this.viewers.add(viewer)
    this.updateFlow()
  }

  unfollow(viewer: Viewer): void {
    if (this.viewers.delete(viewer)) {
      this.updateFlow()
    }
  }

  async snapshot(): Promise<Snapshot> {
    if (!this.screen) {
      throw new RequestError('invalid', 'A program without a terminal has no screen.')
    }

    return this.screen.snapshot()
  }

  // Resolves when the program and everything it started are gone.
  kill(): Promise<void> {
    if (this.isExited) {
      return Promise.resolve()
    }

    this.killing ??= this.endProgram().finally(() => {
      this.killing = null
    })
    return this.killing
  }

  dispose(): void {
    this.viewers.clear()
    this.screen?.dispose()
  }

  // Stops the program while somebody cannot follow it, and lets it go on after that.
  updateFlow(): void {
    const wanted = !this.ending && !this.isExited && this.isBehind()
    if (wanted === this.paused) {
      return
    }

    this.paused = wanted
    if (wanted) {
      this.program.pause()
    } else {
      this.program.resume()
    }
  }

  private isBehind(): boolean {
    if (this.screen && this.screen.pending > MAX_SCREEN_LAG) {
      return true
    }

    return [...this.viewers].some((viewer) => viewer.congested)
  }

  private async endProgram(): Promise<void> {
    this.letFlow()
    if (!this.mainEnded) {
      // Later the number could already belong to another process.
      await killTree(this.program.pid)
    }

    let timer: NodeJS.Timeout | undefined
    const late = new Promise<never>((_resolve, reject) => {
      timer = setTimeout(() => reject(new RequestError('busy', 'The program does not end.')), KILL_TIMEOUT_MS)
    })
    try {
      await Promise.race([this.ended.promise, late])
    } finally {
      clearTimeout(timer)
    }
  }

  private letFlow(): void {
    this.ending = true
    this.updateFlow()
  }

  private receive(data: Buffer): void {
    if (this.isExited || data.length === 0) {
      return
    }

    const offset = this.ring.endOffset
    this.ring.append(data)
    this.screen?.write(data, () => this.updateFlow())
    for (const viewer of this.viewers) {
      this.send(viewer, offset, data)
    }

    this.updateFlow()
  }

  private send(viewer: Viewer, offset: number, data: Buffer): void {
    for (let from = 0; from < data.length; from += MAX_OUTPUT_FRAME) {
      viewer.output(this.id, offset + from, data.subarray(from, from + MAX_OUTPUT_FRAME))
    }
  }

  private finish(exitCode: number | null): void {
    if (this.isExited) {
      return
    }

    this.isExited = true
    this.exitCode = exitCode
    for (const viewer of this.viewers) {
      viewer.exited(this.id, exitCode, this.ring.endOffset)
    }

    this.viewers.clear()
    this.ended.resolve()
    this.onExit(this)
  }

  private afterSnapshot(offset: number): number {
    const from = Math.max(this.ring.startOffset, offset - TAIL_BYTES)
    const bytes = this.ring.read(from)
    return bytes ? offset - incompleteTail(bytes.subarray(0, offset - from)) : offset
  }
}
