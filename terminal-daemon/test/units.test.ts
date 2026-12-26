import assert from 'node:assert/strict'
import { mkdtempSync, readFileSync, rmSync, statSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { leftBehind } from '../src/consoleHosts'
import { incompleteTail } from '../src/incompleteTail'
import { descendants } from '../src/killTree'
import { Log } from '../src/log'
import { toExitCode } from '../src/program'
import { encodeInput, encodeJson, encodeOutput, FrameDecoder, MAX_FRAME_LENGTH, ProtocolError, type Frame } from '../src/protocol'
import { RingBuffer } from '../src/ringBuffer'

test('frames survive every way to split and join them', () => {
  const bytes = Buffer.concat([
    encodeJson({ text: 'höher ✓' }),
    encodeOutput('01ABC', 2 ** 40, Buffer.from([0, 1, 255])),
    encodeInput('x', Buffer.alloc(0)),
    encodeJson({ last: true })
  ])
  const expected: Frame[] = [
    { type: 0, message: { text: 'höher ✓' } },
    { type: 1, sessionId: '01ABC', offset: 2 ** 40, data: Buffer.from([0, 1, 255]) },
    { type: 2, sessionId: 'x', data: Buffer.alloc(0) },
    { type: 0, message: { last: true } }
  ]
  for (let size = 1; size <= bytes.length; size++) {
    const decoder = new FrameDecoder()
    const frames: Frame[] = []
    for (let from = 0; from < bytes.length; from += size) {
      frames.push(...decoder.push(bytes.subarray(from, from + size)))
    }

    assert.deepEqual(frames, expected, `chunks of ${size}`)
  }
})

test('frames have the layout of the contract', () => {
  assert.deepEqual([...encodeOutput('ab', 258, Buffer.from('z'))], [13, 0, 0, 0, 1, 2, 97, 98, 2, 1, 0, 0, 0, 0, 0, 0, 122])
  assert.deepEqual([...encodeInput('ab', Buffer.from('z'))], [5, 0, 0, 0, 2, 2, 97, 98, 122])
  assert.deepEqual([...encodeJson({})], [3, 0, 0, 0, 0, 123, 125])
})

test('a frame of a wrong size or kind is refused', () => {
  const header = Buffer.alloc(4)
  header.writeUInt32LE(MAX_FRAME_LENGTH + 1)
  for (const bytes of [header, Buffer.from([0, 0, 0, 0]), Buffer.from([1, 0, 0, 0, 9]), Buffer.from([2, 0, 0, 0, 0, 123]), Buffer.from([3, 0, 0, 0, 2, 5, 97])]) {
    assert.throws(() => [...new FrameDecoder().push(bytes)], ProtocolError)
  }

  const small = new FrameDecoder()
  small.maxLength = 10
  assert.throws(() => [...small.push(encodeJson({ text: 'too long for a stranger' }))], ProtocolError)
})

test('the ring keeps the last bytes with their offsets', () => {
  const ring = new RingBuffer(10)
  let all = Buffer.alloc(0)
  for (const size of [3, 4, 5, 10, 1, 25, 0, 7]) {
    const data = Buffer.from(Array.from({ length: size }, (_, i) => (all.length + i) % 251))
    all = Buffer.concat([all, data])
    ring.append(data)
    assert.equal(ring.endOffset, all.length)
    assert.equal(ring.startOffset, Math.max(0, all.length - 10))
    for (let from = ring.startOffset; from <= ring.endOffset; from++) {
      assert.deepEqual(ring.read(from), all.subarray(from))
    }

    assert.equal(ring.read(ring.startOffset - 1), null)
    assert.equal(ring.read(ring.endOffset + 1), null)
  }
})

test('the end of an unfinished sequence or character is found', () => {
  const cases: [string | number[], number][] = [
    ['plain', 0],
    ['', 0],
    ['a\x1b[31mred', 0],
    ['a\x1b', 1],
    ['a\x1b[', 2],
    ['a\x1b[38;5;1', 8],
    ['a\x1b(', 2],
    ['a\x1b(B', 0],
    ['a\x1b]0;title', 9],
    ['a\x1b]0;title\x07', 0],
    ['a\x1b]0;title\x1b', 10],
    ['a\x1b]0;title\x1b\\', 0],
    ['a\x1b]0;title\x1b[3', 3],
    ['a\x1b[3\x18', 0],
    ['a✓', 0],
    [[0x61, 0xe2, 0x9c], 2],
    [[0x61, 0xf0], 1],
    [[0x61, 0xf0, 0x9f, 0x98, 0x80], 0],
    [[0x80, 0x80, 0x80, 0x80], 0]
  ]
  for (const [bytes, expected] of cases) {
    assert.equal(incompleteTail(Buffer.from(bytes as string)), expected, JSON.stringify(bytes))
  }
})

test('descendants are found, also with a loop in the table', () => {
  const table = '  1 0\n 10 1\n 11 10\n 12 11\n 20 1\n 30 31\n 31 30\nbroken\n'
  assert.deepEqual(descendants(table, 10).sort(), [11, 12])
  assert.deepEqual(descendants(table, 30), [31])
  assert.deepEqual(descendants(table, 99), [])
})

test('a console host that could belong to a living session stays', () => {
  const ended = [{ from: 1000, to: 1050, living: false }]
  const living = [{ from: 1060, to: 1100, living: true }]
  const hosts = [
    { pid: 1, startedAt: 995 },
    { pid: 2, startedAt: 1040 },
    { pid: 3, startedAt: 1080 },
    { pid: 4, startedAt: 5000 }
  ]
  assert.deepEqual(leftBehind(hosts, ended, living), [1])
  assert.deepEqual(leftBehind(hosts, ended, []), [1, 2])
})

test('exit codes fit into 32 bits with a sign', () => {
  assert.equal(toExitCode(0xc000013a), -1073741510)
  assert.equal(toExitCode(-1073741510), -1073741510)
  assert.equal(toExitCode(3), 3)
  assert.equal(toExitCode(undefined), null)
})

test('the log stays under its limit and keeps the newest lines', () => {
  const folder = mkdtempSync(join(tmpdir(), 'ks-log-'))
  try {
    const file = join(folder, 'daemon.log')
    const log = new Log(file, 4096)
    for (let i = 0; i < 500; i++) {
      log.write('event', { number: i })
      assert.ok(statSync(file).size <= 4096)
    }

    const lines = readFileSync(file, 'utf8').trimEnd().split('\n').map((line) => JSON.parse(line) as { number: number })
    assert.equal(lines.at(-1)?.number, 499)
    assert.ok(lines.length > 10)
  } finally {
    rmSync(folder, { recursive: true, force: true })
  }
})
