const ESC = 0x1b
const BEL = 0x07
const CAN = 0x18
const SUB = 0x1a

type State = 'text' | 'escape' | 'control' | 'string' | 'stringEscape'

// The number of bytes at the end that belong to a character or an escape sequence that is not complete yet.
// A snapshot does not contain them, so a client must get them again with the bytes that follow.
export function incompleteTail(bytes: Buffer): number {
  let state: State = 'text'
  let start = 0
  for (let i = 0; i < bytes.length; i++) {
    const byte = bytes[i]
    if (byte === CAN || byte === SUB) {
      state = 'text'
      continue
    }

    if (state === 'string') {
      state = byte === BEL ? 'text' : byte === ESC ? 'stringEscape' : 'string'
      continue
    }

    if (byte === ESC) {
      state = 'escape'
      start = i
      continue
    }

    if (state === 'stringEscape' && byte !== 0x5c) {
      // Not the end of the text but a new sequence, which also ends the text.
      start = i - 1
    }

    if (state === 'stringEscape' || state === 'escape') {
      state = afterEscape(byte)
      continue
    }

    if (state === 'control' && byte >= 0x40 && byte <= 0x7e) {
      state = 'text'
    }
  }

  return state === 'text' ? incompleteCharacter(bytes) : bytes.length - start
}

function afterEscape(byte: number): State {
  if (byte === 0x5b) {
    return 'control'
  }

  // OSC, DCS, SOS, PM and APC go on until BEL or ESC \.
  if ([0x5d, 0x50, 0x58, 0x5e, 0x5f].includes(byte)) {
    return 'string'
  }

  // Intermediate bytes, for example ESC ( B.
  return byte >= 0x20 && byte <= 0x2f ? 'escape' : 'text'
}

function incompleteCharacter(bytes: Buffer): number {
  for (let back = 1; back <= Math.min(3, bytes.length); back++) {
    const byte = bytes[bytes.length - back]
    if (byte < 0x80) {
      return 0
    }

    if (byte >= 0xc0) {
      const length = byte >= 0xf0 ? 4 : byte >= 0xe0 ? 3 : 2
      return back < length ? back : 0
    }
  }

  return 0
}
