'use strict'
const test = require('node:test')
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const crypto = require('node:crypto')
const { ensureBinary, releaseUrl, cacheDir, sha256File } = require('../lib/launcher')

test('release URL points at the tagged GitHub release asset', () => {
  assert.equal(
    releaseUrl('0.2.0', 'kanban-shift-0.2.0-win-x64.exe'),
    'https://github.com/Dattrong0512/kanban-shift/releases/download/v0.2.0/kanban-shift-0.2.0-win-x64.exe',
  )
})

test('binaries are cached per version under LOCALAPPDATA', () => {
  assert.equal(cacheDir('1.0.0', { LOCALAPPDATA: 'C:\\L' }), path.join('C:\\L', 'KanbanShift', 'bin', '1.0.0'))
})

test('a cached binary with the right hash is used without downloading', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-'))
  const dir = cacheDir('9.9.9', { LOCALAPPDATA: root })
  fs.mkdirSync(dir, { recursive: true })
  const exe = path.join(dir, 'kanban-shift.exe')
  fs.writeFileSync(exe, 'fake-binary')
  const sha256 = crypto.createHash('sha256').update('fake-binary').digest('hex')
  assert.equal(await sha256File(exe), sha256)
  const got = await ensureBinary({ manifest: { version: '9.9.9', file: 'x.exe', sha256 }, env: { LOCALAPPDATA: root }, log: () => {} })
  assert.equal(got, exe)
  fs.rmSync(root, { recursive: true, force: true })
})

test('development copies without checksums refuse to run', async () => {
  await assert.rejects(ensureBinary({ manifest: { version: '0.0.0-dev', file: null, sha256: null }, env: {}, log: () => {} }), /development copy/)
})

test('KANBANSHIFT_BINARY overrides for local builds', async () => {
  const got = await ensureBinary({ manifest: { version: '0.0.0-dev' }, env: { KANBANSHIFT_BINARY: 'C:\\dev\\kanban-shift.exe' }, log: () => {} })
  assert.equal(got, 'C:\\dev\\kanban-shift.exe')
})
