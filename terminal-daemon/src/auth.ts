import { createHmac, randomBytes, timingSafeEqual } from 'node:crypto'

// Both sides prove that they know the token without sending it.
// The HMAC key is the token text (64 hex characters) as UTF-8 bytes.

export const HANDSHAKE_TIMEOUT_MS = 5000

const NONCE = /^[A-Za-z0-9+/=_-]{16,256}$/

export function createToken(): string {
  return randomBytes(32).toString('hex')
}

export function createNonce(): string {
  return randomBytes(16).toString('hex')
}

export function isValidNonce(value: unknown): value is string {
  return typeof value === 'string' && NONCE.test(value)
}

export function daemonProof(token: string, clientNonce: string, daemonNonce: string): string {
  return hmac(token, `daemon:${clientNonce}:${daemonNonce}`)
}

export function clientProof(token: string, clientNonce: string, daemonNonce: string): string {
  return hmac(token, `client:${clientNonce}:${daemonNonce}`)
}

// Constant time for proofs of the same length. Hex case does not matter.
export function proofMatches(expected: string, actual: unknown): boolean {
  if (typeof actual !== 'string') {
    return false
  }

  const left = Buffer.from(expected.toLowerCase(), 'utf8')
  const right = Buffer.from(actual.toLowerCase(), 'utf8')
  if (left.length !== right.length) {
    return false
  }

  return timingSafeEqual(left, right)
}

function hmac(token: string, message: string): string {
  return createHmac('sha256', Buffer.from(token, 'utf8')).update(message, 'utf8').digest('hex')
}
