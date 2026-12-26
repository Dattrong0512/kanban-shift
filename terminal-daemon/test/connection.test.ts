import assert from 'node:assert/strict'
import { once } from 'node:events'
import { existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { connect, createServer, type Socket } from 'node:net'
import { join } from 'node:path'
import { after, before, test } from 'node:test'
import { clientProof, createNonce } from '../src/auth'
import { encodeJson, FrameDecoder } from '../src/protocol'
import { endpointFor } from '../src/singleInstance'
import { statePath } from '../src/stateFile'
import { exitCodeOf, newFolder, nextMessage, startProcess, TestDaemon, until, WINDOWS } from './daemon'

let daemon: TestDaemon

before(async () => {
  daemon = await TestDaemon.start()
})
after(() => daemon.stop())

async function open(): Promise<Socket> {
  const socket = connect(daemon.state.endpoint)
  await once(socket, 'connect')
  return socket
}

// The daemon closes without one more byte.
async function closesSilently(socket: Socket): Promise<void> {
  let extra = 0
  socket.on('data', (chunk: Buffer) => (extra += chunk.length))
  socket.on('error', () => {})
  if (!socket.closed) {
    await once(socket, 'close')
  }

  assert.equal(extra, 0)
}

test('the state file has everything the backend needs, and the endpoint has the agreed form', () => {
  const { protocol, pid, startedAt, token, endpoint, version } = daemon.state
  assert.equal(protocol, 1)
  assert.equal(pid, daemon.process.pid)
  assert.ok(Math.abs(Date.now() - startedAt) < 60_000)
  assert.match(token, /^[0-9a-f]{64}$/)
  assert.match(version, /^\d+\.\d+\.\d+/)
  assert.match(endpoint, WINDOWS ? /^\\\\\.\\pipe\\kanbanshift-[0-9a-f]{16}$/ : /daemon\.sock$/)
})

test('a client with a wrong token gets no answer', async () => {
  const socket = await open()
  const decoder = new FrameDecoder()
  const nonce = createNonce()
  socket.write(encodeJson({ hello: { protocol: 1, nonce } }))
  const { hello } = await nextMessage(socket, decoder)
  socket.write(Buffer.concat([encodeJson({ auth: clientProof('0'.repeat(64), nonce, hello.nonce) }), encodeJson({ id: 1, method: 'list', params: {} })]))
  await closesSilently(socket)
})

test('the proof of the daemon is not accepted as the proof of a client', async () => {
  const socket = await open()
  socket.write(encodeJson({ hello: { protocol: 1, nonce: createNonce() } }))
  const { hello } = await nextMessage(socket, new FrameDecoder())
  socket.write(encodeJson({ auth: hello.proof }))
  await closesSilently(socket)
})

test('a wrong protocol, a request before the handshake and rubbish are closed without an answer', async () => {
  const wrong = [
    encodeJson({ hello: { protocol: 2, nonce: createNonce() } }),
    encodeJson({ hello: { protocol: 1, nonce: '' } }),
    encodeJson({ id: 1, method: 'list', params: {} }),
    Buffer.from('GET / HTTP/1.1\r\n\r\n')
  ]
  for (const bytes of wrong) {
    const socket = await open()
    socket.write(bytes)
    await closesSilently(socket)
  }
})

test('a client that never proves itself is closed after five seconds', async () => {
  const socket = await open()
  const started = Date.now()
  await closesSilently(socket)
  assert.ok(Date.now() - started > 4000)
})

test('requests work when every byte comes alone', async () => {
  const client = await daemon.connect()
  client.socket.setNoDelay(true)
  const answer = client.request('list')
  await answer
  const bytes = encodeJson({ id: 77, method: 'list', params: {} })
  const second = new Promise((resolve) => (client as any).answers.set(77, { resolve }))
  for (const byte of bytes) {
    await new Promise((resolve) => client.socket.write(Buffer.from([byte]), resolve))
  }

  assert.deepEqual(await second, { sessions: [] })
})

test('a wrong request gets an error and the connection goes on', async () => {
  const client = await daemon.connect()
  await assert.rejects(client.request('dance'), { code: 'invalid' })
  await assert.rejects(client.request('attach', { sessionId: 'nobody' }), { code: 'not_found' })
  await assert.rejects(client.request('attach', { sessionId: 5 }), { code: 'invalid' })
  client.input('nobody', 'text for nobody')
  assert.deepEqual(await client.request('list'), { sessions: [] })
})

test('a second daemon for the same folder exits with 3 and changes nothing', async () => {
  const before = readFileSync(statePath(daemon.folder), 'utf8')
  assert.equal(await exitCodeOf(startProcess(daemon.folder)), 3)
  assert.equal(readFileSync(statePath(daemon.folder), 'utf8'), before)
})

test('of two daemons that start together one stays', async () => {
  const folder = newFolder()
  const both = [startProcess(folder), startProcess(folder)]
  const code = await Promise.race(both.map(exitCodeOf))
  assert.equal(code, 3)
  const survivor = both.find((child) => child.exitCode === null)!
  const state = JSON.parse(readFileSync(statePath(folder), 'utf8')) as { pid: number }
  assert.equal(state.pid, survivor.pid)
  survivor.kill()
  await exitCodeOf(survivor)
  rmSync(folder, { recursive: true, force: true })
})

test('an endpoint that answers but proves nothing is not treated as dead', async () => {
  const folder = newFolder()
  const endpoint = endpointFor(folder)
  const stranger = createServer((socket) => {
    socket.on('error', () => {})
    socket.on('data', () => socket.end(encodeJson({ hello: { protocol: 1, version: '1', nonce: createNonce(), proof: '00' } })))
  }).listen(endpoint)
  await once(stranger, 'listening')
  const text = JSON.stringify({ protocol: 1, version: '1', pid: 1, startedAt: 1, endpoint, token: 'f'.repeat(64) })
  writeFileSync(statePath(folder), text)
  assert.equal(await exitCodeOf(startProcess(folder)), 4)
  assert.equal(readFileSync(statePath(folder), 'utf8'), text)
  stranger.close()
  rmSync(folder, { recursive: true, force: true })
})

test('a daemon that died hard is replaced', async () => {
  const first = await TestDaemon.start()
  first.process.kill('SIGKILL')
  await exitCodeOf(first.process)
  const old = first.state.token
  const child = startProcess(first.folder)
  const state = await until('a new state file', () => {
    const now = JSON.parse(readFileSync(statePath(first.folder), 'utf8')) as TestDaemon['state']
    return now.token === old ? null : now
  })
  assert.equal(state.pid, child.pid)
  child.kill()
  await exitCodeOf(child)
  rmSync(first.folder, { recursive: true, force: true })
})

test('the daemon leaves when nobody needs it, but not while a client is there', async () => {
  const idle = await TestDaemon.start({ KANBANSHIFT_DAEMON_IDLE_MS: '400' })
  const client = await idle.connect()
  await client.startScript('s', 'count.mjs', ['1'])
  await client.attach('s')
  await client.waitForExit('s')
  // Longer than the idle time, with requests that prove that it is still there.
  const deadline = Date.now() + 800
  while (Date.now() < deadline) {
    await client.request('list')
  }

  client.close()
  assert.equal(await exitCodeOf(idle.process), 0)
  assert.ok(!existsSync(statePath(idle.folder)))
  await idle.stop()
})

test('the daemon stays without a client while a session lives', async () => {
  const idle = await TestDaemon.start({ KANBANSHIFT_DAEMON_IDLE_MS: '300' })
  const client = await idle.connect()
  await client.startScript('s', 'echo.mjs')
  client.close()
  const alone = await Promise.race([exitCodeOf(idle.process), new Promise((resolve) => setTimeout(resolve, 1000, 'still there'))])
  assert.equal(alone, 'still there')
  const again = await idle.connect()
  await again.request('kill', { sessionId: 's' })
  again.close()
  assert.equal(await exitCodeOf(idle.process), 0)
  await idle.stop()
})

test('the log has no secret', async () => {
  const client = await daemon.connect()
  await client.startScript('secret-test', 'echo.mjs', ['argument-secret'], { env: { ...process.env, KEY: 'env-secret' }, meta: 'meta-secret' })
  await client.attach('secret-test')
  await client.waitForText('secret-test', 'ready')
  client.input('secret-test', 'input-secret\r')
  await client.waitForText('secret-test', 'got <input-secret>')
  await assert.rejects(client.request('start', { sessionId: 'x', file: 'argument-secret' }))
  await client.request('kill', { sessionId: 'secret-test' })
  const log = daemon.log()
  assert.match(log, /session_started/)
  assert.doesNotMatch(log, /-secret/)
  assert.ok(!log.includes(daemon.state.token))
  assert.ok(existsSync(join(daemon.folder, 'daemon.log')))
})
