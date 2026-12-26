import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { cpSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, test } from 'node:test'
import { Problem } from '../src/problem'
import { prepareRuntime, removeOldRuntimes } from '../src/runtimeFiles'

const EXE = process.platform === 'win32' ? '.exe' : ''
let folder: string
let source: string
let root: string

beforeEach(() => {
  folder = mkdtempSync(join(tmpdir(), 'ks-runtime-'))
  source = join(folder, 'resources')
  root = join(folder, 'runtime')
  put(join(source, 'backend', `kanban-shift${EXE}`), 'program one')
  put(join(source, 'terminal-daemon', 'daemon.cjs'), 'daemon')
  put(join(source, 'terminal-daemon', 'node_modules', 'node-pty', 'lib', 'index.js'), 'pty')
  put(join(source, 'tools', 'z3', '1.0', `z3${EXE}`), 'solver')
})
afterEach(() => rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 }))

function put(file: string, text: string): void {
  mkdirSync(join(file, '..'), { recursive: true })
  writeFileSync(file, text, { mode: 0o755 })
}

test('the first start copies all parts, the next one copies nothing', async () => {
  const target = await prepareRuntime({ source, root, version: '1.0.0' })
  assert.equal(target, join(root, '1.0.0'))
  assert.equal(readFileSync(join(target, 'terminal-daemon', 'node_modules', 'node-pty', 'lib', 'index.js'), 'utf8'), 'pty')
  assert.equal(readFileSync(join(target, 'tools', 'z3', '1.0', `z3${EXE}`), 'utf8'), 'solver')
  assert.deepEqual(readdirSync(root), ['1.0.0'])
  const before = statSync(target).birthtimeMs
  await prepareRuntime({ source, root, version: '1.0.0' })
  assert.equal(statSync(target).birthtimeMs, before)
  assert.deepEqual(readdirSync(root), ['1.0.0'])
})

test('a copy with a missing or cut file is made again', async () => {
  const target = await prepareRuntime({ source, root, version: '1.0.0' })
  rmSync(join(target, 'terminal-daemon', 'daemon.cjs'))
  await prepareRuntime({ source, root, version: '1.0.0' })
  assert.equal(readFileSync(join(target, 'terminal-daemon', 'daemon.cjs'), 'utf8'), 'daemon')
  writeFileSync(join(target, 'backend', `kanban-shift${EXE}`), 'pro')
  await prepareRuntime({ source, root, version: '1.0.0' })
  assert.equal(readFileSync(join(target, 'backend', `kanban-shift${EXE}`), 'utf8'), 'program one')
})

test('missing files of the app give a clear problem and leave no half version', async () => {
  rmSync(join(source, 'terminal-daemon'), { recursive: true })
  await assert.rejects(prepareRuntime({ source, root, version: '1.0.0' }), Problem)
  assert.ok(!existsSync(join(root, '1.0.0')))
})

test('old versions and unfinished copies go, the current one and foreign folders stay', async () => {
  await prepareRuntime({ source, root, version: '1.0.0' })
  await prepareRuntime({ source, root, version: '2.0.0' })
  mkdirSync(join(root, '3.0.0-abcd.tmp', 'backend'), { recursive: true })
  mkdirSync(join(root, 'terminals'))
  await removeOldRuntimes(root, '2.0.0')
  assert.deepEqual(readdirSync(root), ['2.0.0', 'terminals'])
})

test('a version whose program runs stays complete until the program ended', async () => {
  const target = await prepareRuntime({ source, root, version: '1.0.0' })
  const program = join(target, 'terminal-daemon', `node${EXE}`)
  cpSync(process.execPath, program)
  const child = spawn(program, ['-e', 'console.log("on"); setInterval(() => {}, 1000)'], { stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true })
  try {
    await once(child.stdout!, 'data')
    await removeOldRuntimes(root, '2.0.0')
    assert.deepEqual(readdirSync(root), ['1.0.0'])
    assert.ok(existsSync(join(target, 'terminal-daemon', 'daemon.cjs')))
    assert.ok(existsSync(join(target, 'backend', `kanban-shift${EXE}`)))
  } finally {
    child.kill()
    await once(child, 'exit')
  }

  await removeOldRuntimes(root, '2.0.0')
  assert.deepEqual(readdirSync(root), [])
})
