import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { after, before, test } from 'node:test'
import { setTimeout as delay } from 'node:timers/promises'
import { Terminal } from '@xterm/headless'
import { MAX_UNSENT_BYTES } from '../src/client'
import { KEPT_BYTES } from '../src/session'
import { isRunning, TestDaemon, until, WINDOWS, type TestClient } from './daemon'

let daemon: TestDaemon
let client: TestClient

before(async () => {
  daemon = await TestDaemon.start({ KANBANSHIFT_DAEMON_SWEEP_MS: '300' })
  client = await daemon.connect()
})
after(() => daemon.stop())

function screenOf(texts: (string | Buffer)[]): Promise<string[]> {
  const terminal = new Terminal({ cols: 80, rows: 24, allowProposedApi: true })
  return new Promise((resolve) => {
    texts.forEach((text) => terminal.write(text))
    terminal.write('', () => {
      const buffer = terminal.buffer.active
      resolve(Array.from({ length: 24 }, (_, row) => buffer.getLine(buffer.viewportY + row)!.translateToString(true)))
    })
  })
}

test('when old bytes are gone, the snapshot and the rest give the same screen as everything', async () => {
  await client.startScript('long', 'count.mjs', ['40000', '79'])
  await client.attach('long')
  await client.waitFor('more output than the ring keeps', () => client.of('long').bytes > KEPT_BYTES + 200_000)
  const late = await daemon.connect()
  const attached = await late.attach('long', 10)
  assert.equal(attached.truncated, true)
  assert.ok(attached.startOffset > 10)
  assert.match(attached.snapshot, /line \d+;/)
  await Promise.all([client.waitForExit('long'), late.waitForExit('long')])
  const whole = client.of('long').all()
  const rest = late.of('long').all()
  assert.ok(rest.equals(whole.subarray(attached.startOffset)))
  const expected = await screenOf([whole])
  assert.match(expected.join('\n'), /line 39999;/)
  assert.deepEqual(await screenOf([attached.snapshot, rest]), expected)
})

test('a slow client stops the program, and then gets everything', async () => {
  const total = 200_000
  const watcher = await daemon.connect()
  await client.startScript('slow', 'count.mjs', [String(total), '100', '0', 'wait'], { kind: 'process' })
  const slow = await daemon.connect()
  // From the first byte on: without a client nothing holds the program back.
  await slow.attach('slow')
  slow.socket.pause()
  client.input('slow', 'go\n')
  const endOffset = async () => (await watcher.request('list')).sessions.find((each: { sessionId: string }) => each.sessionId === 'slow').endOffset as number
  await until('the limit of unsent data', async () => (await endOffset()) >= MAX_UNSENT_BYTES)
  let last = -1
  let since = Date.now()
  // It stands still when nothing changed for half a second.
  await until('the program to stop', async () => {
    const now = await endOffset()
    if (now !== last) {
      last = now
      since = Date.now()
    }

    return Date.now() - since > 500
  })
  assert.ok(last < 2 * MAX_UNSENT_BYTES, `stopped at ${last}`)
  slow.socket.resume()
  const exit = await slow.waitForExit('slow')
  assert.equal(exit.exitCode, 0, slow.of('slow').text().slice(-1000))
  assert.equal(exit.endOffset, total * 101)
  assert.equal(slow.of('slow').bytes, total * 101)
})

test('a slow client that goes away does not hold the program', async () => {
  await client.startScript('left', 'count.mjs', ['100000', '100'], { kind: 'process' })
  const slow = await daemon.connect()
  await slow.attach('left')
  slow.socket.pause()
  await until('the limit', async () => (await client.request('list')).sessions.find((each: { sessionId: string }) => each.sessionId === 'left').endOffset >= MAX_UNSENT_BYTES)
  slow.close()
  await until('the end', async () => (await client.request('list')).sessions.find((each: { sessionId: string }) => each.sessionId === 'left').exited)
})

test('a terminal whose client is slow can be killed, and loses nothing before its exit', async () => {
  await client.startScript('stuck', 'count.mjs', ['400000', '79'])
  const slow = await daemon.connect()
  await slow.attach('stuck')
  slow.socket.pause()
  await until('some output', async () => (await client.request('list')).sessions.find((each: { sessionId: string }) => each.sessionId === 'stuck').endOffset > 500_000)
  await client.request('kill', { sessionId: 'stuck' })
  slow.socket.resume()
  const exit = await slow.waitForExit('stuck')
  assert.equal(slow.of('stuck').end, exit.endOffset)
})

test('a terminal that ends while its client is slow loses nothing', async () => {
  const slow = await daemon.connect()
  await client.startScript('tail', 'echo.mjs')
  await slow.attach('tail')
  await slow.waitForText('tail', 'ready')
  for (const id of ['full1', 'full2', 'full3']) {
    await client.startScript(id, 'count.mjs', ['30000', '100'], { kind: 'process' })
    await client.attach(id)
    await client.waitForExit(id)
  }

  // Three times two megabytes that are not read.
  const replays = ['full1', 'full2', 'full3'].map((id) => slow.attach(id))
  slow.socket.pause()
  const tail = async () => (await client.request('list')).sessions.find((each: { sessionId: string }) => each.sessionId === 'tail')
  const before = (await tail()).endOffset
  client.input('tail', 'one\r')
  await until('the last output before the stop', async () => (await tail()).endOffset > before)
  client.input('tail', 'quit\r')
  // macOS can hold the program until its last output was read, so there the exit may not come yet.
  if (WINDOWS) {
    await until('the exit', async () => (await tail()).exited)
  } else {
    await delay(700)
  }

  slow.socket.resume()
  await Promise.all(replays)
  await slow.waitForExit('tail')
  assert.match(slow.of('tail').text(), /bye/)
})

test('ended terminals leave no console host behind, and living ones keep theirs', { skip: !WINDOWS }, async () => {
  const hosts = () =>
    execFileSync('powershell', ['-NoProfile', '-Command', `@(Get-CimInstance Win32_Process -Filter "Name='conhost.exe' AND ParentProcessId=${daemon.state.pid}").Count`], { windowsHide: true, encoding: 'utf8' }).trim()
  const living = await client.startScript('living', 'echo.mjs')
  await client.attach('living')
  for (const id of ['a', 'b', 'c']) {
    await client.startScript(id, 'count.mjs', ['1'])
    await client.attach(id)
  }

  await Promise.all(['a', 'b', 'c'].map((id) => client.waitForExit(id)))
  await until('the console hosts of the ended terminals to go', () => hosts() === '1')
  client.input('living', 'hello\r')
  await client.waitForText('living', 'got <hello>')
  assert.ok(isRunning(living.pid))
})
