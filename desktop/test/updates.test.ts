import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { test } from 'node:test'
import type { StopResult } from '../src/backend'
import { hasDeveloper, Updates, type Updater } from '../src/updates'

class FakeUpdater extends EventEmitter {
  autoDownload = true
  autoInstallOnAppQuit = true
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

    return { isUpdateAvailable: this.version !== null, updateInfo: { version: this.version ?? '1.0.0' } }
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

function create(stop: () => Promise<StopResult> = async () => ({ stopped: true })) {
  const updater = new FakeUpdater()
  const calls = { stops: 0, failures: 0 }
  const updates = new Updates(updater as unknown as Updater, {
    stopBackend: () => {
      calls.stops++
      return stop()
    },
    installFailed: () => {
      calls.failures++
    }
  })
  const states: string[] = []
  updates.onChange((update) => states.push('percent' in update ? `${update.state} ${update.percent}` : update.state))
  return { updater, updates, states, calls }
}

const URL = 'https://github.com/Dattrong0512/kanban-shift/releases/tag/v2.0.0'

test('without an updater nothing is supported', async () => {
  const updates = new Updates(null, { stopBackend: () => assert.fail(), installFailed: () => assert.fail() })
  assert.deepEqual(await updates.check(), { state: 'unsupported' })
  assert.deepEqual(await updates.install(), { installing: false, busy: [] })
})

test('a check loads nothing by itself', async () => {
  const { updater, updates, states } = create()
  assert.equal(updater.autoDownload, false)
  assert.equal(updater.autoInstallOnAppQuit, false)
  assert.deepEqual(updates.update, { state: 'none' })
  const [first, second] = await Promise.all([updates.check(), updates.check()])
  assert.deepEqual(first, { state: 'available', version: '2.0.0', url: URL })
  assert.equal(second, first)
  assert.equal(updater.checks, 1)
  assert.equal(updater.downloads, 0)
  assert.deepEqual(states, ['checking', 'available'])
})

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
  const results = await Promise.all([updates.install(), updates.install()])
  assert.deepEqual(results, [{ installing: true, busy: [] }, { installing: true, busy: [] }])
  assert.deepEqual(states, ['checking', 'available', 'downloading 0', 'downloading 42', 'ready'])
  assert.equal(calls.stops, 1)
  assert.deepEqual(updater.installs, [[true, true]])
})

test('while a workflow runs the update waits, and is not loaded again', async () => {
  let busy = ['SHOP-21: Implement']
  const { updater, updates } = create(async () => (busy.length > 0 ? { stopped: false, busy } : { stopped: true }))
  await updates.check()
  assert.deepEqual(await updates.install(), { installing: false, busy: ['SHOP-21: Implement'] })
  assert.deepEqual(updates.update, { state: 'ready', version: '2.0.0', url: URL })
  assert.equal(updater.installs.length, 0)
  assert.equal((await updates.check()).state, 'ready')
  busy = []
  assert.deepEqual(await updates.install(), { installing: true, busy: [] })
  assert.equal(updater.downloads, 1)
})

test('install without a found update does nothing', async () => {
  const { updater, updates, calls } = create()
  assert.deepEqual(await updates.install(), { installing: false, busy: [] })
  assert.equal(calls.stops + updater.downloads, 0)
})

test('a failed download keeps the backend', async () => {
  const { updater, updates, calls } = create()
  await updates.check()
  updater.offline = true
  assert.deepEqual(await updates.install(), { installing: false, busy: [] })
  assert.equal(updates.update.state, 'failed')
  assert.equal(calls.stops, 0)
})

test('a backend that does not answer is not replaced', async () => {
  const { updater, updates } = create(() => Promise.reject(new Error('no answer')))
  await updates.check()
  assert.deepEqual(await updates.install(), { installing: false, busy: [] })
  assert.equal(updates.update.state, 'failed')
  assert.equal(updater.installs.length, 0)
})

test('when the installer fails the backend starts again', async () => {
  const { updater, updates, calls } = create()
  await updates.check()
  updater.emit('error', new Error('not about the installer'))
  assert.equal(calls.failures, 0)
  await updates.install()
  updater.emit('error', new Error('blocked'))
  updater.emit('error', new Error('blocked again'))
  assert.equal(updates.update.state, 'failed')
  assert.equal(calls.failures, 1)
})

test('a listener can leave', async () => {
  const { updates } = create()
  let calls = 0
  updates.onChange(() => calls++)()
  await updates.check()
  assert.equal(calls, 0)
})

test('only the signature of a known developer counts', () => {
  assert.equal(hasDeveloper('Executable=/Applications/x\nAuthority=Developer ID Application: Someone (ABC)\nTeamIdentifier=ABC'), true)
  assert.equal(hasDeveloper('Signature=adhoc\nTeamIdentifier=not set'), false)
  assert.equal(hasDeveloper('code object is not signed at all'), false)
})
