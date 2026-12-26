import assert from 'node:assert/strict'
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { after, test } from 'node:test'
import { readWindowState, writeWindowState } from '../src/windowState'

const folder = mkdtempSync(join(tmpdir(), 'ks-window-'))
const file = join(folder, 'window.json')
const screens = [{ x: 0, y: 0, width: 1920, height: 1040 }]
after(() => rmSync(folder, { recursive: true, force: true }))

test('the window opens where it was', () => {
  const state = { bounds: { x: 50, y: 60, width: 1000, height: 700 }, maximized: true }
  writeWindowState(file, state)
  assert.deepEqual(readWindowState(file, screens), state)
})

test('a place on a display that is gone is not used', () => {
  writeWindowState(file, { bounds: { x: 3000, y: 60, width: 1000, height: 700 }, maximized: false })
  assert.deepEqual(readWindowState(file, screens), { bounds: { width: 1000, height: 700 }, maximized: false })
})

test('a missing or broken file gives the normal size', () => {
  const normal = { bounds: { width: 1360, height: 860 }, maximized: false }
  assert.deepEqual(readWindowState(join(folder, 'nothing'), screens), normal)
  for (const text of ['', '{}', '{"bounds":{"x":0,"y":0,"width":5,"height":5}}', '{"bounds":{"x":"0"}}']) {
    writeFileSync(file, text)
    assert.deepEqual(readWindowState(file, screens), normal)
  }
})
