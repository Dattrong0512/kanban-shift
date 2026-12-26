import assert from 'node:assert/strict'
import { tmpdir } from 'node:os'
import { realpathSync } from 'node:fs'
import { after, before, test } from 'node:test'
import { isRunning, TestDaemon, until, WINDOWS, type TestClient } from './daemon'

let daemon: TestDaemon
let client: TestClient

before(async () => {
  daemon = await TestDaemon.start({ OF_THE_DAEMON: 'x' })
  client = await daemon.connect()
})
after(() => daemon.stop())

test('a new session: the answer is the session, and following it from 0 gives everything', async () => {
  const session = await client.startScript('first', 'count.mjs', ['3', '0', '5'], { meta: 'mine' })
  assert.equal(session.sessionId, 'first')
  assert.equal(session.kind, 'pty')
  assert.ok(session.pid > 0)
  assert.equal(session.exitCode, null)
  assert.equal(session.exited, false)
  assert.equal(session.owner, null)
  assert.equal(session.meta, 'mine')
  assert.deepEqual([session.cols, session.rows], [80, 24])
  const attached = await client.attach('first')
  assert.equal(attached.startOffset, 0)
  assert.equal(attached.truncated, false)
  assert.equal(attached.snapshot, undefined)
  assert.equal(attached.session.pid, session.pid)

  const exit = await client.waitForExit('first')
  const received = client.of('first')
  assert.equal(exit.exitCode, 5)
  assert.equal(received.start, 0)
  assert.equal(exit.endOffset, received.end)
  assert.match(received.text(), /line 0;\s+line 1;\s+line 2;/)
})

test('an ended session can still be read: output first, then its exit', async () => {
  await client.startScript('ended', 'count.mjs', ['2000'], { kind: 'process' })
  await client.attach('ended')
  await client.waitForExit('ended')
  const whole = client.of('ended').all()

  const other = await daemon.connect()
  const attached = await other.attach('ended', 100)
  assert.equal(attached.session.exited, true)
  assert.equal(attached.session.exitCode, 0)
  await other.waitForExit('ended')
  assert.deepEqual(other.of('ended').all(), whole.subarray(100))

  await other.attach('ended', whole.length)
  assert.equal((await other.waitForExit('ended')).endOffset, whole.length)
  await assert.rejects(other.attach('ended', whole.length + 1), { code: 'invalid' })

  await client.request('forget', { sessionId: 'ended' })
  await assert.rejects(client.request('attach', { sessionId: 'ended' }), { code: 'not_found' })
})

test('a client that comes while output runs gets every byte once', async () => {
  await client.startScript('busy', 'count.mjs', ['60000'])
  await client.attach('busy')
  const late = await Promise.all([1, 2, 3].map(() => daemon.connect()))
  for (const [index, other] of late.entries()) {
    await client.waitFor('more output', () => client.of('busy').bytes > (index + 1) * 50_000)
    await other.attach('busy', index * 40_000)
  }

  await Promise.all([client, ...late].map((each) => each.waitForExit('busy')))
  const whole = client.of('busy').all()
  for (const [index, other] of late.entries()) {
    assert.equal(other.of('busy').start, index * 40_000)
    assert.ok(other.of('busy').all().equals(whole.subarray(index * 40_000)), `client ${index}`)
  }

  const numbers = [...client.of('busy').text().matchAll(/line (\d+);/g)].map((match) => Number(match[1]))
  assert.equal(numbers.length, 60000)
  assert.ok(numbers.every((number, index) => number === index))
})

test('input and size reach the program', async () => {
  await client.startScript('talk', 'echo.mjs', [], { cols: 90, rows: 30 })
  await client.attach('talk')
  await client.waitForText('talk', 'ready 90x30')
  client.input('talk', 'höher ✓\r')
  await client.waitForText('talk', 'got <höher ✓>')
  await client.request('resize', { sessionId: 'talk', cols: 120, rows: 40 })
  client.input('talk', 'size\r')
  await client.waitForText('talk', 'size 120x40')
  await assert.rejects(client.request('resize', { sessionId: 'talk', cols: 0, rows: 40 }), { code: 'invalid' })
  const { sessions } = await client.request('list')
  const session = sessions.find((each: { sessionId: string }) => each.sessionId === 'talk')
  assert.deepEqual([session.cols, session.rows, session.exited], [120, 40, false])
  const screen = await client.request('snapshot', { sessionId: 'talk' })
  assert.deepEqual([screen.cols, screen.rows], [120, 40])
  assert.match(screen.data, /got <höher ✓>/)
  assert.ok(screen.offset <= client.of('talk').end)

  await assert.rejects(client.request('forget', { sessionId: 'talk' }), { code: 'busy' })
  await assert.rejects(client.startScript('talk', 'echo.mjs'), { code: 'exists' })
  await assert.rejects(client.request('shutdown', { force: false }), { code: 'busy' })
  client.input('talk', 'quit\r')
  assert.equal((await client.waitForExit('talk')).exitCode, 7)
  // After the exit both are too late, but no error of the daemon.
  client.input('talk', 'more')
  assert.deepEqual(await client.request('resize', { sessionId: 'talk', cols: 80, rows: 24 }), {})
})

test('input that comes before the program is ready is not lost', async () => {
  await client.startScript('early', 'echo.mjs')
  client.input('early', 'quit\r')
  await client.attach('early')
  assert.equal((await client.waitForExit('early')).exitCode, 7)
})

test('a detached client gets nothing more', async () => {
  const other = await daemon.connect()
  await client.startScript('quiet', 'echo.mjs')
  await client.attach('quiet')
  await other.attach('quiet')
  await other.waitForText('quiet', 'ready')
  await other.request('detach', { sessionId: 'quiet' })
  const bytes = other.of('quiet').bytes
  client.input('quiet', 'hello\r')
  await client.waitForText('quiet', 'got <hello>')
  await other.request('list')
  assert.equal(other.of('quiet').bytes, bytes)
  await client.request('kill', { sessionId: 'quiet' })
  await other.request('list')
  assert.equal(other.of('quiet').exit, null)
})

test('a plain program has no terminal, its exact bytes, and the environment that was given', async () => {
  const system = WINDOWS ? { SystemRoot: process.env.SystemRoot! } : {}
  const cwd = realpathSync.native(tmpdir())
  await client.startScript('plain', 'details.mjs', ['with space', 'quo"te', ''], { kind: 'process', cwd, env: { ONLY: 'this', ...system } })
  await client.attach('plain')
  await client.waitForExit('plain')
  const details = JSON.parse(client.of('plain').text())
  assert.deepEqual(details.args, ['with space', 'quo"te', ''])
  assert.equal(details.tty, false)
  assert.equal(details.cwd.toLowerCase(), cwd.toLowerCase())
  assert.equal(details.env.ONLY, 'this')
  assert.equal(details.env.OF_THE_DAEMON, undefined)
  await assert.rejects(client.request('snapshot', { sessionId: 'plain' }), { code: 'invalid' })
})

test('a raw command line reaches a Windows program unchanged', { skip: !WINDOWS }, async () => {
  const cmd = `${process.env.SystemRoot}\\System32\\cmd.exe`
  for (const kind of ['pty', 'process']) {
    await client.start({ sessionId: `raw-${kind}`, kind, file: cmd, args: '/d /s /c "echo "a b" ^& c"' })
    await client.attach(`raw-${kind}`)
    await client.waitForExit(`raw-${kind}`)
    assert.match(client.of(`raw-${kind}`).text(), /"a b" & c/)
  }

  const script = 'console.log(JSON.stringify(process.argv.slice(1)))'
  await client.start({ sessionId: 'raw-node', kind: 'process', file: process.execPath, args: `-e "${script}" one "two three"` })
  await client.attach('raw-node')
  await client.waitForExit('raw-node')
  assert.deepEqual(JSON.parse(client.of('raw-node').text()), ['one', 'two three'])
})

test('a program that cannot start gives an error, and the others go on', async () => {
  for (const kind of ['pty', 'process']) {
    await assert.rejects(client.start({ sessionId: 'no', kind, file: 'C:\\nothing\\here.exe' }), { code: 'start_failed' }, kind)
    await assert.rejects(client.startScript('no', 'echo.mjs', [], { kind, cwd: 'C:\\nothing' }), { code: 'start_failed' }, kind)
  }

  await assert.rejects(client.startScript('no', 'echo.mjs', [], { env: { A: 1 } }), { code: 'invalid' })
  await assert.rejects(client.startScript('no', 'echo.mjs', [], { owner: 'nobody' }), { code: 'not_found' })
  assert.equal((await client.request('list')).sessions.some((each: { sessionId: string }) => each.sessionId === 'no'), false)
})

test('meta is kept and limited', async () => {
  await client.startScript('meta', 'echo.mjs')
  assert.deepEqual(await client.request('setMeta', { sessionId: 'meta', meta: 'ä'.repeat(8192) }), {})
  await assert.rejects(client.request('setMeta', { sessionId: 'meta', meta: 'ä'.repeat(8193) }), { code: 'too_large' })
  const other = await daemon.connect()
  assert.equal((await other.attach('meta')).session.meta, 'ä'.repeat(8192))
  await client.request('kill', { sessionId: 'meta' })
})

test('kill ends the whole tree before it answers', async () => {
  for (const kind of ['pty', 'process']) {
    const id = `tree-${kind}`
    await client.startScript(id, 'tree.mjs', [], { kind })
    await client.attach(id)
    await client.waitForText(id, 'pid0=')
    await client.waitFor('the end of the line', () => /pid0=\d+;/.test(client.of(id).text()))
    const pids = [...client.of(id).text().matchAll(/pid\d=(\d+);/g)].map((match) => Number(match[1]))
    assert.equal(pids.length, 3)
    assert.ok(pids.every(isRunning))
    await Promise.all([client.request('kill', { sessionId: id }), client.request('kill', { sessionId: id })])
    assert.deepEqual(pids.filter(isRunning), [])
    assert.notEqual(client.of(id).exit, null)
    assert.deepEqual(await client.request('kill', { sessionId: id }), {})
  }
})

test('a program that ends takes its background programs out of the terminal', async () => {
  await client.startScript('leaves', 'orphan.mjs')
  await client.attach('leaves')
  await client.waitForExit('leaves')
  const pid = Number(/orphan=(\d+);/.exec(client.of('leaves').text())![1])
  await until('the end of the background program', () => !isRunning(pid))
})

test('an owner takes its companion with it', async () => {
  await client.startScript('owner', 'echo.mjs')
  const companion = await client.startScript('companion', 'tree.mjs', [], { kind: 'process', owner: 'owner' })
  assert.equal(companion.owner, 'owner')
  await client.attach('companion')
  await client.attach('owner')
  await client.waitForText('owner', 'ready')
  client.input('owner', 'quit\r')
  await client.waitForExit('owner')
  await client.waitForExit('companion')
  assert.ok(!isRunning(companion.pid))
})
