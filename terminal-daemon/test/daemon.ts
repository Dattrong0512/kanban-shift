import assert from 'node:assert/strict'
import { spawn, type ChildProcess } from 'node:child_process'
import { once } from 'node:events'
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { connect, type Socket } from 'node:net'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { clientProof, createNonce, daemonProof } from '../src/auth'
import { encodeInput, encodeJson, FRAME_JSON, FRAME_OUTPUT, FrameDecoder, type Frame } from '../src/protocol'
import type { SessionInfo } from '../src/session'
import { readState, statePath, type DaemonState } from '../src/stateFile'

export const WINDOWS = process.platform === 'win32'
export const DAEMON = join(import.meta.dirname, '..', 'dist', 'daemon.cjs')
export const WAIT_MS = 20_000

export type Message = Record<string, any>

export function program(name: string): string {
  return join(import.meta.dirname, 'programs', name)
}

// Tries again until `find` gives something. For states that send no event, such as files and processes.
export async function until<T>(what: string, find: () => T | Promise<T>, limit = WAIT_MS): Promise<NonNullable<T>> {
  const deadline = Date.now() + limit
  for (;;) {
    const found = await find()
    if (found) {
      return found
    }

    assert.ok(Date.now() < deadline, `Timed out: ${what}`)
    await delay(20)
  }
}

export function isRunning(pid: number): boolean {
  try {
    process.kill(pid, 0)
    return true
  } catch {
    return false
  }
}

export function newFolder(): string {
  return mkdtempSync(join(tmpdir(), 'ks-daemon-'))
}

// Started like the backend does it: without a console and without any stream.
export function startProcess(folder: string, env: Record<string, string> = {}): ChildProcess {
  return spawn(process.execPath, [DAEMON, '--state', folder], {
    detached: true,
    windowsHide: true,
    stdio: 'ignore',
    env: { ...process.env, ...env }
  })
}

export async function exitCodeOf(child: ChildProcess): Promise<number | null> {
  if (child.exitCode === null && child.signalCode === null) {
    await once(child, 'exit')
  }

  return child.exitCode
}

export class TestDaemon {
  private readonly clients: TestClient[] = []

  private constructor(
    readonly folder: string,
    readonly process: ChildProcess,
    readonly state: DaemonState
  ) {}

  static async start(env: Record<string, string> = {}, folder = newFolder()): Promise<TestDaemon> {
    const child = startProcess(folder, env)
    const state = await until('the state file', () => (existsSync(statePath(folder)) ? readState(folder) : null))
    return new TestDaemon(folder, child, state)
  }

  async connect(): Promise<TestClient> {
    const client = await TestClient.connect(this.state)
    this.clients.push(client)
    return client
  }

  log(): string {
    return readFileSync(join(this.folder, 'daemon.log'), 'utf8')
  }

  async stop(): Promise<void> {
    if (this.process.exitCode === null) {
      const client = await this.connect()
      await client.request('shutdown', { force: true })
      await exitCodeOf(this.process)
    }

    for (const client of this.clients) {
      client.close()
    }

    rmSync(this.folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 })
  }
}

// Everything that arrived for one session, in order.
export class Received {
  start = -1
  readonly chunks: Buffer[] = []
  bytes = 0
  exit: Message | null = null

  get end(): number {
    return this.start + this.bytes
  }

  all(): Buffer {
    return Buffer.concat(this.chunks)
  }

  text(): string {
    return this.all().toString('utf8')
  }
}

export class TestClient {
  readonly received = new Map<string, Received>()
  private readonly decoder = new FrameDecoder()
  private readonly answers = new Map<number, { resolve(value: any): void; reject(error: Error): void }>()
  private readonly waiting = new Set<() => void>()
  private nextId = 0

  private constructor(readonly socket: Socket) {}

  static async connect(state: DaemonState): Promise<TestClient> {
    const { socket, decoder } = await shakeHands(state)
    const client = new TestClient(socket)
    client.decoder.maxLength = decoder.maxLength
    socket.on('data', (chunk) => client.receive(chunk))
    socket.on('error', () => {})
    socket.on('close', () => client.fail())
    return client
  }

  request(method: string, params: Message = {}): Promise<any> {
    const id = ++this.nextId
    this.socket.write(encodeJson({ id, method, params }))
    return new Promise((resolve, reject) => this.answers.set(id, { resolve, reject }))
  }

  start(params: Message): Promise<SessionInfo> {
    return this.request('start', { kind: 'pty', args: [], cwd: import.meta.dirname, env: { ...process.env }, cols: 80, rows: 24, ...params })
  }

  // Runs one of the programs in test/programs.
  startScript(sessionId: string, name: string, args: string[] = [], more: Message = {}): Promise<SessionInfo> {
    return this.start({ sessionId, file: process.execPath, args: [program(name), ...args], ...more })
  }

  attach(sessionId: string, afterOffset = 0): Promise<Message> {
    this.received.set(sessionId, new Received())
    return this.request('attach', { sessionId, afterOffset })
  }

  input(sessionId: string, text: string): void {
    this.socket.write(encodeInput(sessionId, Buffer.from(text, 'utf8')))
  }

  of(sessionId: string): Received {
    return this.received.get(sessionId)!
  }

  async waitFor(what: string, check: () => boolean): Promise<void> {
    const limit = AbortSignal.timeout(WAIT_MS)
    while (!check()) {
      await new Promise<void>((resolve, reject) => {
        const again = () => {
          this.waiting.delete(again)
          resolve()
        }
        this.waiting.add(again)
        limit.addEventListener('abort', () => reject(new Error(`Timed out: ${what}`)), { once: true })
      })
    }
  }

  waitForText(sessionId: string, text: string): Promise<void> {
    return this.waitFor(`the text "${text}"`, () => this.of(sessionId).text().includes(text))
  }

  async waitForExit(sessionId: string): Promise<Message> {
    await this.waitFor(`the exit of ${sessionId}`, () => this.of(sessionId).exit !== null)
    return this.of(sessionId).exit!
  }

  close(): void {
    this.socket.destroy()
  }

  private receive(chunk: Buffer): void {
    for (const frame of this.decoder.push(chunk)) {
      this.handle(frame)
    }

    for (const again of [...this.waiting]) {
      again()
    }
  }

  private handle(frame: Frame): void {
    if (frame.type === FRAME_OUTPUT) {
      const received = this.of(frame.sessionId)
      assert.equal(received.exit, null, 'output after the exit')
      if (received.start < 0) {
        received.start = frame.offset
      }

      assert.equal(frame.offset, received.end, 'a byte was lost or came twice')
      received.chunks.push(Buffer.from(frame.data))
      received.bytes += frame.data.length
      return
    }

    assert.equal(frame.type, FRAME_JSON)
    const message = (frame as { message: Message }).message
    if (message.event === 'exit') {
      const received = this.of(message.sessionId)
      assert.equal(received.exit, null, 'two exits')
      received.exit = message
      return
    }

    const answer = this.answers.get(message.id)!
    this.answers.delete(message.id)
    if (message.error) {
      answer.reject(Object.assign(new Error(message.error.message), { code: message.error.code }))
    } else {
      answer.resolve(message.result)
    }
  }

  private fail(): void {
    for (const answer of this.answers.values()) {
      answer.reject(new Error('The connection closed.'))
    }

    this.answers.clear()
  }
}

async function shakeHands(state: DaemonState): Promise<{ socket: Socket; decoder: FrameDecoder }> {
  const socket = connect(state.endpoint)
  await once(socket, 'connect')
  const decoder = new FrameDecoder()
  const nonce = createNonce()
  socket.write(encodeJson({ hello: { protocol: 1, nonce } }))
  const { hello } = await nextMessage(socket, decoder)
  assert.equal(hello.protocol, 1)
  assert.equal(hello.proof, daemonProof(state.token, nonce, hello.nonce))
  socket.write(encodeJson({ auth: clientProof(state.token, nonce, hello.nonce) }))
  assert.deepEqual(await nextMessage(socket, decoder), { ready: true })
  return { socket, decoder }
}

// The next answer during a handshake, where only one frame can come.
export async function nextMessage(socket: Socket, decoder: FrameDecoder): Promise<Message> {
  for (;;) {
    const [chunk] = (await once(socket, 'data')) as [Buffer]
    for (const frame of decoder.push(chunk)) {
      assert.equal(frame.type, FRAME_JSON)
      return (frame as { message: Message }).message
    }
  }
}

export function hasCode(code: string) {
  return (error: unknown) => {
    assert.equal((error as { code?: string }).code, code)
    return true
  }
}
