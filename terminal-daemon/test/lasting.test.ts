import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { rmSync } from 'node:fs'
import { test } from 'node:test'
import { readState } from '../src/stateFile'
import { DAEMON, isRunning, newFolder, program, TestClient, TestDaemon, until } from './daemon'

test('a session goes on after its client died hard, with the same process and without a gap', async () => {
  const daemon = await TestDaemon.start()
  try {
    const child = spawn(process.execPath, ['--import', 'tsx', program('client.ts'), daemon.folder], { stdio: ['ignore', 'pipe', 'inherit'] })
    const failed = once(child, 'exit').then(() => {
      throw new Error('The client ended before it said anything.')
    })
    const [line] = await Promise.race([once(child.stdout, 'data') as Promise<[Buffer]>, failed])
    const { pid, offset } = JSON.parse(line.toString()) as { pid: number; offset: number }
    child.kill('SIGKILL')
    await once(child, 'exit')

    const client = await daemon.connect()
    const { sessions } = await client.request('list')
    assert.equal(sessions.length, 1)
    assert.equal(sessions[0].pid, pid)
    assert.equal(sessions[0].exited, false)
    assert.ok(isRunning(pid))
    const attached = await client.attach('lasting', offset)
    assert.equal(attached.startOffset, offset)
    client.input('lasting', 'still here\r')
    await client.waitForText('lasting', 'got <still here>')
  } finally {
    await daemon.stop()
  }
})

test('the daemon and its programs go on after the process that started it died hard', async () => {
  const folder = newFolder()
  const script = `require('child_process').spawn(process.execPath, [${JSON.stringify(DAEMON)}, '--state', ${JSON.stringify(folder)}], { detached: true, windowsHide: true, stdio: 'ignore' }); setInterval(() => {}, 1000)`
  const parent = spawn(process.execPath, ['-e', script], { stdio: 'ignore' })
  const state = await until('the state file', () => readState(folder))
  const client = await TestClient.connect(state)
  const session = await client.startScript('s', 'echo.mjs')
  parent.kill('SIGKILL')
  await once(parent, 'exit')
  await client.attach('s')
  client.input('s', 'hello\r')
  await client.waitForText('s', 'got <hello>')
  assert.ok(isRunning(state.pid))
  await client.request('shutdown', { force: true })
  assert.ok(!isRunning(session.pid))
  await until('the end of the daemon', () => !isRunning(state.pid))
  client.close()
  rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 })
})
