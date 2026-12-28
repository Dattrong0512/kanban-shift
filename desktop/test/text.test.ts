import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { test } from 'node:test'
import { errorPage, readAction, startPage } from '../src/errorPage'
import { menuTemplate } from '../src/menu'
import { Problem } from '../src/problem'
import { format, text, translate } from '../src/text'
import { localizeUpdate } from '../src/updates'

const read = (language: string) => JSON.parse(readFileSync(join(import.meta.dirname, '..', 'src', 'locales', `${language}.json`), 'utf8')) as Record<string, string>
const en = read('en')
const vi = read('vi')
const html = (url: string) => decodeURIComponent(url.slice(url.indexOf(',') + 1))
const places = (value: string) => [...value.matchAll(/\{\w+\}/g)].map(([place]) => place).sort()

test('both languages have the same keys and the same places for values', () => {
  assert.deepEqual(Object.keys(vi).sort(), Object.keys(en).sort())
  for (const [key, value] of Object.entries(en)) {
    assert.notEqual(value.trim(), '', key)
    assert.notEqual(vi[key].trim(), '', key)
    assert.deepEqual(places(vi[key]), places(value), key)
  }
})

test('the Vietnamese texts are in one Unicode form, so accents never fall apart', () => {
  for (const [key, value] of Object.entries(vi)) {
    assert.equal(value, value.normalize('NFC'), key)
  }
})

test('a text gets its values, and a missing translation is English', () => {
  assert.equal(translate('en', 'update.available', { version: '2.0.0' }), 'KanbanShift 2.0.0 is available')
  assert.equal(translate('vi', 'update.available', { version: '2.0.0' }), vi['update.available'].replace('{version}', '2.0.0'))
  assert.equal(format({}, 'update.available', { version: '2.0.0' }), 'KanbanShift 2.0.0 is available')
  // A value is never read as another place.
  assert.equal(translate('en', 'update.available', { version: '{version}$&' }), 'KanbanShift {version}$& is available')
})

test('the pages of the app follow the language', () => {
  assert.match(html(startPage('en')), /<html lang="en">[^]*KanbanShift starts/)
  const starting = html(startPage('vi'))
  assert.match(starting, /<html lang="vi">/)
  assert.ok(starting.includes(vi['start.loading']))
  assert.ok(!starting.includes(en['start.loading']))

  const problem = new Problem(text('problem.exited'), text('problem.exited.hint', { code: 9 }))
  assert.equal(problem.message, 'KanbanShift stopped before it was ready.')
  assert.equal(problem.hint, 'Try again. Exit code: 9.')
  const page = html(errorPage(problem, 'vi'))
  assert.match(page, /<html lang="vi">/)
  for (const expected of [vi['problem.exited'], vi['problem.exited.hint'].replace('{code}', '9'), vi['action.retry'], vi['action.quit']]) {
    assert.ok(page.includes(expected), expected)
  }
  assert.deepEqual([...page.matchAll(/href="([^"]+)"/g)].map((match) => readAction(match[1])), ['retry', 'quit'])
})

test('a text of the backend stays as it is beside a translated one', () => {
  const page = html(errorPage(new Problem('The port is in use.', text('problem.again')), 'vi'))
  assert.ok(page.includes('The port is in use.'))
  assert.ok(page.includes(vi['problem.again']))
})

test('the message of a failed update follows the language, and nothing else changes', () => {
  const failed = { state: 'failed', reason: 'download', message: en['update.failed.download'] } as const
  assert.deepEqual(localizeUpdate(failed, 'en'), failed)
  assert.deepEqual(localizeUpdate(failed, 'vi'), { ...failed, message: vi['update.failed.download'] })
  const waiting = { state: 'waiting', version: '2.0.0', url: 'https://example.test/', busy: ['SHOP-21: Implement'] } as const
  assert.deepEqual(localizeUpdate({ ...waiting, busy: [...waiting.busy] }, 'vi'), waiting)
})

interface Item {
  role?: string
  label?: string
  type?: string
  accelerator?: string
  submenu?: Item[]
}

const flat = (items: Item[]): Item[] => items.flatMap((item) => [item, ...flat(item.submenu ?? [])])

test('every entry of the menu has a label in the language and keeps its role', () => {
  for (const mac of [false, true]) {
    const [english, vietnamese] = (['en', 'vi'] as const).map((language) => flat(menuTemplate({ mac, packaged: true, language }) as Item[]).filter((item) => item.type !== 'separator'))
    assert.deepEqual(vietnamese.map((item) => [item.role, item.accelerator]), english.map((item) => [item.role, item.accelerator]))
    for (const [index, { label }] of vietnamese.entries()) {
      const key = Object.keys(en).find((each) => each.startsWith('menu.') && en[each] === english[index].label)
      assert.ok(key, english[index].label)
      assert.equal(label, vi[key])
    }
  }
})

test('the menu keeps its shortcuts, and the developer tools stay out of a packaged app', () => {
  const windows = flat(menuTemplate({ mac: false, packaged: true, language: 'en' }) as Item[])
  assert.deepEqual(windows.map((item) => item.role).filter(Boolean), ['reload', 'resetZoom', 'zoomIn', 'zoomOut', 'togglefullscreen'])
  assert.equal(windows.find((item) => item.role === 'reload')?.accelerator, 'F5')
  assert.ok(flat(menuTemplate({ mac: false, packaged: false, language: 'en' }) as Item[]).some((item) => item.role === 'toggleDevTools'))

  const mac = menuTemplate({ mac: true, packaged: true, language: 'vi' }) as Item[]
  assert.deepEqual(mac.map((item) => item.role), ['appMenu', 'editMenu', undefined, 'windowMenu'])
  const roles = flat(mac).map((item) => item.role)
  for (const role of ['about', 'services', 'hide', 'hideOthers', 'unhide', 'quit', 'undo', 'redo', 'cut', 'copy', 'paste', 'pasteAndMatchStyle', 'delete', 'selectAll', 'minimize', 'zoom', 'front']) {
    assert.ok(roles.includes(role), role)
  }
  assert.equal(flat(mac).find((item) => item.role === 'reload')?.accelerator, 'Cmd+R')
})
