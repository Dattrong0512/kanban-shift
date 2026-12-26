import assert from 'node:assert/strict'
import { once } from 'node:events'
import { createServer, type AddressInfo } from 'node:net'
import { join } from 'node:path'
import { test } from 'node:test'
import { readAnswer, readStarted, readStopped, startBackend, stopBackendWhenIdle, waitUntilGone } from '../src/backend'
import { Problem } from '../src/problem'

const fake = (mode: string) => ({ file: process.execPath, args: [join(import.meta.dirname, 'programs', 'answers.mjs'), mode] })

const problem = (message: RegExp, hint: RegExp) => (error: unknown) => {
  assert.ok(error instanceof Problem)
  assert.match(error.message, message)
  assert.match(error.hint, hint)
  return true
}

test('only a line with an answer counts', () => {
  assert.deepEqual(readAnswer('{"ok":true,"url":"x"}'), { ok: true, url: 'x' })
  for (const line of ['', 'warning: something', '{"ok":"yes"}', '[1]', 'null', '{"ok":true']) {
    assert.equal(readAnswer(line), null, line)
  }
})

test('a started backend has an address on this computer', () => {
  const running = readStarted({ ok: true, url: 'http://127.0.0.1:5123/signin?code=1', version: '1.2.3', pid: 12 })
  assert.deepEqual(running, { url: 'http://127.0.0.1:5123/signin?code=1', origin: 'http://127.0.0.1:5123', version: '1.2.3', pid: 12 })
  for (const url of [undefined, '', 'https://example.com', 'http://127.0.0.1.example.com/', 'http://user:pw@127.0.0.1:1/', 'file:///C:/x']) {
    assert.throws(() => readStarted({ ok: true, url }), Problem, String(url))
  }
})

test('the message and the hint of the backend reach the user', () => {
  assert.throws(() => readStarted({ ok: false, message: 'The port is in use.', hint: 'Close it.' }), problem(/port is in use/, /Close it/))
  assert.throws(() => readStarted({ ok: false }), problem(/could not start/, /Try again/))
})

test('a busy backend says what runs', () => {
  assert.deepEqual(readStopped({ ok: true, stopped: true }), { stopped: true })
  assert.deepEqual(readStopped({ ok: true, stopped: false, busy: ['SHOP-21: Implement', 5] }), { stopped: false, busy: ['SHOP-21: Implement'] })
})

test('the program gets the arguments of the contract', async () => {
  const started = await startBackend(fake('arguments'), 'C:\\Program Files\\KanbanShift.exe')
  assert.deepEqual(JSON.parse(decodeURIComponent(new URL(started.url).search.slice(1))), ['--desktop', '--desktop-exe', 'C:\\Program Files\\KanbanShift.exe'])
  assert.deepEqual(await stopBackendWhenIdle(fake('stop'), 2), { stopped: false, busy: ['--stop', '--when-idle', '--terminal-protocol', '2'] })
  assert.deepEqual(await stopBackendWhenIdle(fake('stop'), null), { stopped: false, busy: ['--stop', '--when-idle', '--terminal-protocol', '0'] })
})

test('the answer counts at once, also when the program goes on', async () => {
  assert.equal((await startBackend(fake('stays'), 'x', 20_000)).pid, 7)
})

test('an answer in two pieces after other lines is read', async () => {
  assert.equal((await startBackend(fake('noise'), 'x')).pid, 8)
})

test('a program that ends, hangs or does not exist gives a clear problem', async () => {
  await assert.rejects(startBackend(fake('crash'), 'x'), problem(/stopped before it was ready/, /Exit code: 9/))
  await assert.rejects(startBackend(fake('hang'), 'x', 500), problem(/did not answer in time/, /Try again/))
  await assert.rejects(startBackend({ file: join(import.meta.dirname, 'nothing.exe'), args: [] }, 'x'), problem(/could not be started/, /security software/))
})

test('a backend is gone only after a while without an answer', async () => {
  const server = createServer((socket) => socket.destroy()).listen(0, '127.0.0.1')
  await once(server, 'listening')
  const { port } = server.address() as AddressInfo
  const origin = `http://127.0.0.1:${port}`
  let gone = false
  const waiting = waitUntilGone(origin, new AbortController().signal, 20, 400).then(() => {
    gone = true
  })
  // A restart that is shorter than the limit.
  server.close()
  await once(server, 'close')
  const again = createServer((socket) => socket.destroy()).listen(port, '127.0.0.1')
  await once(again, 'connection')
  assert.equal(gone, false)
  again.close()
  await waiting
  assert.equal(gone, true)
})

test('nobody waits for a backend after the window closed', async () => {
  const stop = new AbortController()
  const waiting = waitUntilGone('http://127.0.0.1:9', stop.signal, 10_000)
  stop.abort()
  await assert.rejects(waiting, { name: 'AbortError' })
})
