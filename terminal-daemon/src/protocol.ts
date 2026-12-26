// Wire format of the terminal daemon, protocol version 1 (docs/plans/desktop-workspace.md, section 2).
// A frame is: u32 LE length, u8 type, body. The length counts the type byte and the body.

export const PROTOCOL_VERSION = 1
export const MAX_FRAME_LENGTH = 8 * 1024 * 1024

export const FRAME_JSON = 0
export const FRAME_OUTPUT = 1
export const FRAME_INPUT = 2

export type JsonFrame = { type: typeof FRAME_JSON; message: unknown }
export type OutputFrame = { type: typeof FRAME_OUTPUT; sessionId: string; offset: number; data: Buffer }
export type InputFrame = { type: typeof FRAME_INPUT; sessionId: string; data: Buffer }
export type Frame = JsonFrame | OutputFrame | InputFrame

export type ErrorCode = 'invalid' | 'not_found' | 'exists' | 'start_failed' | 'busy' | 'too_large'

export class ProtocolError extends Error {}

export class RequestError extends Error {
  constructor(
    readonly code: ErrorCode,
    message: string
  ) {
    super(message)
  }
}

const SESSION_ID = /^[\x21-\x7e]{1,255}$/

export function isValidSessionId(value: unknown): value is string {
  return typeof value === 'string' && SESSION_ID.test(value)
}

export function encodeJson(message: unknown): Buffer {
  const body = Buffer.from(JSON.stringify(message), 'utf8')
  return Buffer.concat([header(FRAME_JSON, body.length), body])
}

export function encodeOutput(sessionId: string, offset: number, data: Buffer): Buffer {
  const id = sessionIdBytes(sessionId)
  const prefix = Buffer.allocUnsafe(1 + id.length + 8)
  prefix.writeUInt8(id.length, 0)
  id.copy(prefix, 1)
  prefix.writeBigUInt64LE(BigInt(offset), 1 + id.length)
  return Buffer.concat([header(FRAME_OUTPUT, prefix.length + data.length), prefix, data])
}

export function encodeInput(sessionId: string, data: Buffer): Buffer {
  const id = sessionIdBytes(sessionId)
  const prefix = Buffer.allocUnsafe(1 + id.length)
  prefix.writeUInt8(id.length, 0)
  id.copy(prefix, 1)
  return Buffer.concat([header(FRAME_INPUT, prefix.length + data.length), prefix, data])
}

function sessionIdBytes(sessionId: string): Buffer {
  if (!isValidSessionId(sessionId)) {
    throw new ProtocolError('invalid session id')
  }

  return Buffer.from(sessionId, 'ascii')
}

function header(type: number, bodyLength: number): Buffer {
  const length = 1 + bodyLength
  if (length > MAX_FRAME_LENGTH) {
    throw new ProtocolError('frame too large')
  }

  const bytes = Buffer.allocUnsafe(5)
  bytes.writeUInt32LE(length, 0)
  bytes.writeUInt8(type, 4)
  return bytes
}

// Collects chunks and returns whole frames. Chunks may split or join frames anywhere.
export class FrameDecoder {
  // A stranger may not make the daemon keep megabytes, so the server starts with a small limit.
  maxLength = MAX_FRAME_LENGTH

  private chunks: Buffer[] = []
  private buffered = 0

  private peekLength(): number | null {
    if (this.buffered < 4) {
      return null
    }

    if (this.chunks[0].length < 4) {
      this.chunks = [Buffer.concat(this.chunks, this.buffered)]
    }

    return this.chunks[0].readUInt32LE(0)
  }

  // A generator, so that a frame can change `maxLength` for the next one in the same chunk.
  *push(chunk: Buffer): Generator<Frame, void> {
    if (chunk.length > 0) {
      this.chunks.push(chunk)
      this.buffered += chunk.length
    }

    for (;;) {
      const length = this.peekLength()
      if (length === null) {
        return
      }

      if (length < 1 || length > this.maxLength) {
        throw new ProtocolError('bad frame length')
      }

      if (this.buffered < 4 + length) {
        return
      }

      const bytes = this.take(4 + length)
      yield parseFrame(bytes.subarray(4))
    }
  }

  private take(count: number): Buffer {
    const first = this.chunks[0]
    let taken: Buffer
    if (first.length >= count) {
      taken = first.subarray(0, count)
      const rest = first.subarray(count)
      this.chunks.shift()
      if (rest.length > 0) {
        this.chunks.unshift(rest)
      }
    } else {
      const all = Buffer.concat(this.chunks, this.buffered)
      taken = all.subarray(0, count)
      const rest = all.subarray(count)
      this.chunks = rest.length > 0 ? [rest] : []
    }

    this.buffered -= count
    return taken
  }
}

function parseFrame(body: Buffer): Frame {
  const type = body[0]
  const rest = body.subarray(1)
  if (type === FRAME_JSON) {
    return { type: FRAME_JSON, message: parseJson(rest) }
  }

  if (type === FRAME_OUTPUT) {
    const { sessionId, after } = readSessionId(rest)
    if (rest.length < after + 8) {
      throw new ProtocolError('short output frame')
    }

    const offset = rest.readBigUInt64LE(after)
    if (offset > BigInt(Number.MAX_SAFE_INTEGER)) {
      throw new ProtocolError('offset too large')
    }

    return { type: FRAME_OUTPUT, sessionId, offset: Number(offset), data: rest.subarray(after + 8) }
  }

  if (type === FRAME_INPUT) {
    const { sessionId, after } = readSessionId(rest)
    return { type: FRAME_INPUT, sessionId, data: rest.subarray(after) }
  }

  throw new ProtocolError('unknown frame type')
}

function readSessionId(rest: Buffer): { sessionId: string; after: number } {
  if (rest.length < 1) {
    throw new ProtocolError('missing session id')
  }

  const length = rest[0]
  if (length < 1 || rest.length < 1 + length) {
    throw new ProtocolError('bad session id length')
  }

  const sessionId = rest.subarray(1, 1 + length).toString('latin1')
  if (!isValidSessionId(sessionId)) {
    throw new ProtocolError('bad session id')
  }

  return { sessionId, after: 1 + length }
}

function parseJson(bytes: Buffer): unknown {
  try {
    return JSON.parse(bytes.toString('utf8'))
  } catch {
    throw new ProtocolError('bad json')
  }
}
