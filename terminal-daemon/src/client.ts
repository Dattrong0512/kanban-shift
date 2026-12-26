import type { Socket } from 'node:net'
import { clientProof, createNonce, daemonProof, HANDSHAKE_TIMEOUT_MS, isValidNonce, proofMatches } from './auth'
import { errorCode, type Log } from './log'
import {
  encodeJson, encodeOutput, FRAME_INPUT, FRAME_JSON, FrameDecoder, MAX_FRAME_LENGTH, PROTOCOL_VERSION, ProtocolError, RequestError, type Frame
} from './protocol'
import type { Viewer } from './session'
import type { Params } from './startRequest'

export const MAX_UNSENT_BYTES = 4 * 1024 * 1024
const RESUME_UNSENT_BYTES = 1024 * 1024
const MAX_STRANGER_FRAME = 64 * 1024

export interface ClientHost {
  readonly token: string
  readonly version: string
  readonly log: Log
  ready(client: Client): void
  request(client: Client, method: string, params: Params, answer: (result: unknown) => void): Promise<void>
  input(sessionId: string, data: Buffer): void
  relieved(client: Client): void
  closed(client: Client): void
}

type Stage = 'hello' | 'auth' | 'ready' | 'closed'

// One connection. It gets no answer before it proved the token.
export class Client implements Viewer {
  congested = false
  private stage: Stage = 'hello'
  private nonces = { client: '', daemon: '' }
  private readonly decoder = new FrameDecoder()
  private readonly deadline: NodeJS.Timeout

  constructor(
    private readonly socket: Socket,
    private readonly host: ClientHost
  ) {
    this.decoder.maxLength = MAX_STRANGER_FRAME
    this.deadline = setTimeout(() => this.refuse('auth_timeout'), HANDSHAKE_TIMEOUT_MS)
    socket.on('data', (chunk) => this.receive(chunk))
    socket.on('error', () => this.close())
    socket.on('end', () => this.close())
    socket.on('close', () => this.close())
  }

  output(sessionId: string, offset: number, data: Buffer): void {
    this.send(encodeOutput(sessionId, offset, data))
  }

  exited(sessionId: string, exitCode: number | null, endOffset: number): void {
    this.send(encodeJson({ event: 'exit', sessionId, exitCode, endOffset }))
  }

  // Lets the other side read what was sent before the connection ends.
  finish(): Promise<void> {
    return new Promise((resolve) => {
      if (this.stage === 'closed') {
        resolve()
        return
      }

      this.socket.once('close', () => resolve())
      this.socket.end()
    })
  }

  close(): void {
    if (this.stage === 'closed') {
      return
    }

    const wasReady = this.stage === 'ready'
    this.stage = 'closed'
    clearTimeout(this.deadline)
    this.socket.destroy()
    if (wasReady) {
      this.host.closed(this)
    }
  }

  private receive(chunk: Buffer): void {
    try {
      for (const frame of this.decoder.push(chunk)) {
        this.handle(frame)
        if (this.stage === 'closed') {
          return
        }
      }
    } catch (error) {
      this.refuse(error instanceof ProtocolError ? 'bad_frame' : errorCode(error))
    }
  }

  private handle(frame: Frame): void {
    if (this.stage !== 'ready') {
      this.shakeHands(frame)
      return
    }

    if (frame.type === FRAME_INPUT) {
      this.host.input(frame.sessionId, frame.data)
      return
    }

    if (frame.type !== FRAME_JSON) {
      throw new ProtocolError('unexpected frame')
    }

    const { id, method, params } = asObject(frame.message)
    if (!Number.isSafeInteger(id) || typeof method !== 'string') {
      throw new ProtocolError('bad request')
    }

    void this.answer(id as number, method, params === undefined || params === null ? {} : params)
  }

  private shakeHands(frame: Frame): void {
    if (frame.type !== FRAME_JSON) {
      this.refuse('auth_failed')
      return
    }

    if (this.stage === 'hello') {
      this.greet(asObject(asObject(frame.message).hello))
      return
    }

    const { auth } = asObject(frame.message)
    if (!proofMatches(clientProof(this.host.token, this.nonces.client, this.nonces.daemon), auth)) {
      this.refuse('auth_failed')
      return
    }

    clearTimeout(this.deadline)
    this.stage = 'ready'
    this.decoder.maxLength = MAX_FRAME_LENGTH
    this.send(encodeJson({ ready: true }))
    this.host.ready(this)
  }

  private greet(hello: Params): void {
    if (hello.protocol !== PROTOCOL_VERSION || !isValidNonce(hello.nonce)) {
      this.refuse('wrong_protocol')
      return
    }

    this.nonces = { client: hello.nonce, daemon: createNonce() }
    this.stage = 'auth'
    const proof = daemonProof(this.host.token, this.nonces.client, this.nonces.daemon)
    this.send(encodeJson({ hello: { protocol: PROTOCOL_VERSION, version: this.host.version, nonce: this.nonces.daemon, proof } }))
  }

  private async answer(id: number, method: string, params: unknown): Promise<void> {
    try {
      if (typeof params !== 'object' || params === null || Array.isArray(params)) {
        throw new RequestError('invalid', '"params" is wrong.')
      }

      await this.host.request(this, method, params as Params, (result) => this.send(encodeJson({ id, result })))
    } catch (error) {
      const known = toRequestError(error)
      this.host.log.write('request_failed', { method: methodName(method), code: known.code, cause: known === error ? undefined : errorCode(error) })
      this.send(encodeJson({ id, error: { code: known.code, message: known.message } }))
    }
  }

  private send(frame: Buffer): void {
    if (this.stage === 'closed' || !this.socket.writable) {
      return
    }

    this.socket.write(frame, () => this.relieve())
    if (this.socket.writableLength >= MAX_UNSENT_BYTES) {
      this.congested = true
    }
  }

  private relieve(): void {
    if (this.congested && this.socket.writableLength <= RESUME_UNSENT_BYTES) {
      this.congested = false
      this.host.relieved(this)
    }
  }

  private refuse(code: string): void {
    this.host.log.write('connection_refused', { code })
    this.close()
  }
}

function asObject(value: unknown): Params {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as Params) : {}
}

function toRequestError(error: unknown): RequestError {
  if (error instanceof RequestError) {
    return error
  }

  return error instanceof ProtocolError
    ? new RequestError('too_large', 'The answer is too large.')
    : new RequestError('invalid', 'The terminal service could not do this.')
}

// A client may send any text as a method, and only known names belong into the log.
function methodName(method: string): string {
  return /^[A-Za-z]{1,20}$/.test(method) ? method : 'unknown'
}
