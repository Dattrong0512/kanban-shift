import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { mock, test } from 'node:test'
import type { StopResult } from '../src/backend'
import type { UpdateMode } from '../src/contract'
import { readUpdateMode, updateNotices, writeUpdateMode } from '../src/updateMode'
import { hasDeveloper, Updates, type UpdateOptions, type Updater } from '../src/updates'
import { PROTOCOL_VERSION } from '../../terminal-daemon/src/protocol'

class FakeUpdater extends EventEmitter {
  autoDownload = true
  autoInstallOnAppQuit = true
  vendor: { terminalProtocol?: unknown } | undefined = { terminalProtocol: 3 }
  version: string | null = '2.0.0'
  offline = false
  checks = 0
  downloads = 0
  installs: unknown[][] = []

  async checkForUpdates() {
    this.checks++
    if (this.offline) {
      throw new Error('net::ERR_INTERNET_DISCONNECTED https://secret.example')
    }

    return { isUpdateAvailable: this.version !== null, updateInfo: { version: this.version ?? '1.0.0', vendor: this.vendor } }
  }

  async downloadUpdate() {
    this.downloads++
    this.emit('download-progress', { percent: 41.6 })
    if (this.offline) {
      throw new Error('offline')
    }
  }

  quitAndInstall(...args: unknown[]) {
    this.installs.push(args)
  }
}

function create({ mode = 'check', canInstall = true, stop = async () => ({ stopped: true }) }: { mode?: UpdateMode; canInstall?: boolean; stop?: () => Promise<StopResult> } = {}) {
  const updater = new FakeUpdater()
  const calls = { stops: [] as (number | null)[], starts: 0, saved: [] as UpdateMode[] }
  const options: UpdateOptions = {
    mode,
    canInstall,
    saveMode: (next) => void calls.saved.push(next),
    stopBackend: (terminalProtocol) => {
      calls.stops.push(terminalProtocol)
      return stop()
    },
    startBackend: () => void calls.starts++
  }
  const updates = new Updates(updater as unknown as Updater, options)
  const states: string[] = []
  updates.onChange((update) => states.push('percent' in update ? `${update.state} ${update.percent}` : update.state))
  return { updater, updates, states, calls }
}

const URL = 'https://github.com/Dattrong0512/kanban-shift/releases/tag/v2.0.0'
const FOUND = { version: '2.0.0', url: URL }

// Lets everything run that waits for a promise, while the clock stands still.
async function settle(): Promise<void> {
  for (let turn = 0; turn < 20; turn++) {
    await Promise.resolve()
  }
}

async function withClock(run: (forward: (ms: number) => Promise<void>) => Promise<void>): Promise<void> {
  mock.timers.enable({ apis: ['setTimeout'] })
  try {
    await run(async (ms) => {
      mock.timers.tick(ms)
      await settle()
    })
  } finally {
    mock.timers.reset()
  }
}

const HOUR = 60 * 60 * 1000

test('without an updater nothing is supported', async () => {
  const none = () => assert.fail()
  const updates = new Updates(null, { mode: 'install', canInstall: true, saveMode: none, stopBackend: none, startBackend: none })
  assert.deepEqual(await updates.check(), { state: 'unsupported' })
  assert.deepEqual(await updates.install(), { state: 'unsupported' })
})

test('a check loads nothing by itself', async () => {
  const { updater, updates, states } = create()
  assert.equal(updater.autoDownload, false)
  assert.equal(updater.autoInstallOnAppQuit, false)
  assert.deepEqual(updates.update, { state: 'none' })
  const [first, second] = await Promise.all([updates.check(), updates.check()])
  assert.deepEqual(first, { state: 'available', ...FOUND, manual: false })
  assert.equal(second, first)
  assert.equal(updater.checks, 1)
  assert.equal(updater.downloads, 0)
  assert.deepEqual(states, ['checking', 'available'])
})

test('Check looks after the start and every six hours, and installs nothing', () =>
  withClock(async (forward) => {
    const { updater, updates, states } = create()
    updates.start()
    await forward(9_000)
    assert.equal(updater.checks, 0)
    await forward(1_000)
    assert.equal(updater.checks, 1)
    assert.deepEqual(states, ['available'])
    await forward(6 * HOUR)
    assert.equal(updater.checks, 2)
    assert.equal(updater.downloads, 0)
    updates.stop()
    await forward(6 * HOUR)
    assert.equal(updater.checks, 2)
  }))

test('Install loads the update, but only quitting or the user installs it', () =>
  withClock(async (forward) => {
    const { updater, updates, calls } = create({ mode: 'install' })
    assert.equal(updater.autoInstallOnAppQuit, true)
    updates.start()
    await forward(10_000)
    assert.deepEqual(updates.update, { state: 'ready', ...FOUND })
    await forward(12 * HOUR)
    assert.equal(updater.downloads, 1)
    assert.equal(calls.stops.length + updater.installs.length, 0)
  }))

test('Off looks only when the user asks', () =>
  withClock(async (forward) => {
    const { updater, updates, calls } = create({ mode: 'off' })
    updates.start()
    await forward(24 * HOUR)
    assert.equal(updater.checks, 0)
    assert.equal((await updates.check()).state, 'available')

    updates.setMode('install')
    await forward(0)
    assert.equal(updates.update.state, 'ready')
    assert.equal(updater.autoInstallOnAppQuit, true)
    updates.setMode('off')
    assert.equal(updater.autoInstallOnAppQuit, false)
    assert.deepEqual(calls.saved, ['install', 'off'])
  }))

test('a check in the background fails in silence', () =>
  withClock(async (forward) => {
    const { updater, updates, states } = create()
    updater.offline = true
    updates.start()
    await forward(10_000)
    assert.equal(updater.checks, 1)
    assert.deepEqual(updates.update, { state: 'none' })
    assert.deepEqual(states, ['none'])
  }))

test('no newer version, and no internet', async () => {
  const { updater, updates } = create()
  updater.version = null
  assert.deepEqual(await updates.check(), { state: 'none' })
  updater.offline = true
  const failed = await updates.check()
  assert.equal(failed.state, 'failed')
  assert.doesNotMatch(JSON.stringify(failed), /secret|net::/)
  updater.offline = false
  updater.version = '2.0.0'
  assert.equal((await updates.check()).state, 'available')
})

test('install loads the update, stops the backend and starts the installer once', async () => {
  const { updater, updates, states, calls } = create()
  await updates.check()
  await Promise.all([updates.install(), updates.install()])
  assert.deepEqual(states, ['checking', 'available', 'downloading 0', 'downloading 42', 'ready', 'installing'])
  assert.deepEqual(calls.stops, [3])
  assert.deepEqual(updater.installs, [[true, true]])
})

test('an update that does not name its terminal protocol counts as unknown', async () => {
  const { updater, updates, calls } = create()
  updater.vendor = undefined
  await updates.check()
  await updates.install()
  assert.deepEqual(calls.stops, [null])
})

test('the update waits for running work and then goes on by itself', () =>
  withClock(async (forward) => {
    let busy = ['SHOP-21: Implement']
    const { updater, updates, calls } = create({ stop: async () => (busy.length > 0 ? { stopped: false, busy } : { stopped: true }) })
    await updates.check()
    assert.deepEqual(await updates.install(), { state: 'waiting', ...FOUND, busy: ['SHOP-21: Implement'] })
    assert.equal((await updates.check()).state, 'waiting')
    busy = ['2 terminals']
    await forward(15_000)
    assert.deepEqual(updates.update, { state: 'waiting', ...FOUND, busy: ['2 terminals'] })
    assert.equal(updater.installs.length, 0)
    busy = []
    await forward(15_000)
    assert.equal(updates.update.state, 'installing')
    assert.equal(updater.installs.length, 1)
    assert.equal(updater.downloads, 1)
    assert.equal(calls.stops.length, 3)
  }))

test('Later ends the wait', () =>
  withClock(async (forward) => {
    const { updater, updates, calls } = create({ stop: async () => ({ stopped: false, busy: ['SHOP-21: Implement'] }) })
    await updates.check()
    await updates.install()
    assert.deepEqual(updates.cancel(), { state: 'ready', ...FOUND })
    await forward(60_000)
    assert.equal(calls.stops.length, 1)
    assert.equal(updater.installs.length, 0)
  }))

test('Later in the moment of the stop brings the backend back', async () => {
  let answer: (result: StopResult) => void = () => {}
  const { updater, updates, calls } = create({ stop: () => new Promise((resolve) => (answer = resolve)) })
  await updates.check()
  const installing = updates.install()
  await settle()
  updates.cancel()
  answer({ stopped: true })
  assert.equal((await installing).state, 'ready')
  assert.equal(calls.starts, 1)
  assert.equal(updater.installs.length, 0)
})

test('a copy that cannot replace itself only tells where the new version is', () =>
  withClock(async (forward) => {
    const { updater, updates, calls } = create({ mode: 'install', canInstall: false })
    assert.equal(updater.autoInstallOnAppQuit, false)
    updates.start()
    await forward(10_000)
    assert.deepEqual(updates.update, { state: 'available', ...FOUND, manual: true })
    await updates.install()
    assert.equal(updater.downloads + calls.stops.length, 0)
  }))

test('install without a found update does nothing', async () => {
  const { updater, updates, calls } = create()
  assert.deepEqual(await updates.install(), { state: 'none' })
  assert.equal(calls.stops.length + updater.downloads, 0)
})

test('a failed download keeps the backend', async () => {
  const { updater, updates, calls } = create()
  await updates.check()
  updater.offline = true
  assert.equal((await updates.install()).state, 'failed')
  assert.equal(calls.stops.length, 0)
})

test('a backend that does not answer is not replaced', async () => {
  const { updater, updates } = create({ stop: () => Promise.reject(new Error('no answer')) })
  await updates.check()
  assert.equal((await updates.install()).state, 'failed')
  assert.equal(updater.installs.length, 0)
})

test('when the installer fails the backend starts again', async () => {
  const { updater, updates, calls } = create()
  await updates.check()
  updater.emit('error', new Error('not about the installer'))
  assert.equal(calls.starts, 0)
  await updates.install()
  updater.emit('error', new Error('blocked'))
  updater.emit('error', new Error('blocked again'))
  assert.equal(updates.update.state, 'failed')
  assert.equal(calls.starts, 1)
})

test('a failure says what failed, so that its message can change the language', async () => {
  const reasons: unknown[] = []
  const collect = ({ update }: Updates) => reasons.push(update.state === 'failed' && update.reason)

  const offline = create()
  offline.updater.offline = true
  await offline.updates.check()
  collect(offline.updates)

  const loading = create()
  await loading.updates.check()
  loading.updater.offline = true
  await loading.updates.install()
  collect(loading.updates)

  const stuck = create({ stop: () => Promise.reject(new Error('no answer')) })
  await stuck.updates.check()
  await stuck.updates.install()
  collect(stuck.updates)

  const blocked = create()
  await blocked.updates.check()
  await blocked.updates.install()
  blocked.updater.emit('error', new Error('blocked'))
  collect(blocked.updates)
  assert.deepEqual(reasons, ['check', 'download', 'stop', 'install'])
})

test('a listener can leave', async () => {
  const { updates } = create()
  let calls = 0
  updates.onChange(() => calls++)()
  await updates.check()
  assert.equal(calls, 0)
})

test('the mode is Check until the user chooses another one', () => {
  const folder = mkdtempSync(join(tmpdir(), 'ks-mode-'))
  const file = join(folder, 'updates.json')
  try {
    assert.equal(readUpdateMode(file), 'check')
    writeUpdateMode(file, 'off')
    assert.equal(readUpdateMode(file), 'off')
    for (const broken of ['{"mode":"always"}', 'null', '{']) {
      writeFileSync(file, broken)
      assert.equal(readUpdateMode(file), 'check', broken)
    }
  } finally {
    rmSync(folder, { recursive: true, force: true })
  }
})

test('announces each update once across checks, download progress and restart', () => {
  const folder = mkdtempSync(join(tmpdir(), 'ks-update-notice-'))
  const file = join(folder, 'notified.txt')
  const announced: string[] = []
  const announce = (version: string) => announced.push(version)
  const available = { state: 'available', version: '2.0.0', url: 'https://example.test/v2.0.0', manual: false } as const
  try {
    const receive = updateNotices(file, announce)
    receive({ state: 'checking' })
    receive(available)
    receive({ ...available, state: 'downloading', percent: 18 })
    receive({ ...available, state: 'ready' })
    receive(available)

    const afterRestart = updateNotices(file, announce)
    afterRestart(available)
    afterRestart({ ...available, version: '2.1.0' })
    assert.deepEqual(announced, ['2.0.0', '2.1.0'])
    assert.equal(readFileSync(file, 'utf8'), '2.1.0')
  } finally {
    rmSync(folder, { recursive: true, force: true })
  }
})

test('a release names the protocol of its terminal daemon', () => {
  const root = join(import.meta.dirname, '..')
  assert.match(readFileSync(join(root, 'electron-builder.yml'), 'utf8'), new RegExp(`^ +terminalProtocol: ${PROTOCOL_VERSION}$`, 'm'))
  const backend = readFileSync(join(root, '..', 'backend', 'KanbanShift', 'Infrastructure', 'Terminals', 'DaemonConnection.cs'), 'utf8')
  assert.match(backend, new RegExp(`const int Protocol = ${PROTOCOL_VERSION};`))
})

test('the installer brings the tools that the backend looks for', () => {
  const root = join(import.meta.dirname, '..')
  const read = (...path: string[]) => readFileSync(join(root, ...path), 'utf8')
  const modules = join('..', 'backend', 'KanbanShift', 'Modules')
  const cli = JSON.parse(read('tools', 'package.json')).dependencies['@playwright/cli']
  assert.match(read(modules, 'BrowserQa', 'PlaywrightLocator.cs'), new RegExp(`const string Version = "${cli}";`))
  const z3 = JSON.parse(read('tools', 'z3.json')) as { version: string; assets: Record<string, { name: string; sha256: string }> }
  const backend = read(modules, 'FormalVerification', 'Z3.cs')
  assert.match(backend, new RegExp(`const string Version = "${z3.version}";`))
  for (const { name, sha256 } of Object.values(z3.assets)) {
    assert.ok(backend.includes(`("${name}", "${sha256}")`), name)
  }
})

test('only the signature of a known developer counts', () => {
  assert.equal(hasDeveloper('Executable=/Applications/x\nAuthority=Developer ID Application: Someone (ABC)\nTeamIdentifier=ABC'), true)
  assert.equal(hasDeveloper('Signature=adhoc\nTeamIdentifier=not set'), false)
  assert.equal(hasDeveloper('code object is not signed at all'), false)
})
