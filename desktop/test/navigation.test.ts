import assert from 'node:assert/strict'
import { test } from 'node:test'
import { errorPage, readAction, startPage } from '../src/errorPage'
import { backendOrigin, decideNavigation, decideNewWindow, isPermissionAllowed } from '../src/navigation'
import { readNote } from '../src/note'
import { Problem } from '../src/problem'

const ORIGIN = 'http://127.0.0.1:5123'

test('only an address on this computer is a backend', () => {
  assert.equal(backendOrigin('http://localhost:80/x'), 'http://localhost')
  assert.equal(backendOrigin('http://[::1]:5/'), 'http://[::1]:5')
  assert.equal(backendOrigin('https://127.0.0.1/'), null)
  assert.equal(backendOrigin(5), null)
})

test('the window stays on the backend', () => {
  const expected = {
    [`${ORIGIN}/tickets?x=1#y`]: 'allow',
    'http://127.0.0.1:5124/': 'external',
    'http://localhost:5123/': 'external',
    'https://github.com/Dattrong0512/kanban-shift': 'external',
    'http://127.0.0.1:5123@evil.example/': 'block',
    'https://user:pw@example.com/': 'block',
    'file:///C:/Windows/System32/calc.exe': 'block',
    'javascript:alert(1)': 'block',
    'data:text/html,x': 'block',
    'about:blank': 'block',
    'ms-settings:': 'block',
    'mailto:someone@example.com': 'block',
    'blob:http://127.0.0.1:5123/1': 'block',
    'not an address': 'block'
  }
  for (const [url, decision] of Object.entries(expected)) {
    assert.equal(decideNavigation(url, ORIGIN), decision, url)
  }

  assert.equal(decideNavigation(`${ORIGIN}/`, null), 'external')
})

test('only a file of the backend opens a new window', () => {
  assert.equal(decideNewWindow(`${ORIGIN}/api/tickets/1/evidence/2`, ORIGIN), 'allow')
  assert.equal(decideNewWindow('https://github.com/', ORIGIN), 'external')
  assert.equal(decideNewWindow(`${ORIGIN}/file`, ORIGIN), 'block')
  assert.equal(decideNewWindow('file:///etc/passwd', ORIGIN), 'block')
})

test('the page may use the clipboard and nothing else', () => {
  assert.equal(isPermissionAllowed('clipboard-read', `${ORIGIN}/x`, ORIGIN), true)
  assert.equal(isPermissionAllowed('clipboard-sanitized-write', ORIGIN, ORIGIN), true)
  assert.equal(isPermissionAllowed('clipboard-read', 'https://example.com/', ORIGIN), false)
  assert.equal(isPermissionAllowed('clipboard-read', ORIGIN, null), false)
  for (const permission of ['media', 'geolocation', 'notifications', 'openExternal', 'fullscreen', 'usb', 'display-capture']) {
    assert.equal(isPermissionAllowed(permission, ORIGIN, ORIGIN), false, permission)
  }
})

test('the error page shows text as text and has two actions', () => {
  const url = errorPage(new Problem('<b>No & "disk"</b>', "it's <script>alert(1)</script>"))
  const html = decodeURIComponent(url.slice(url.indexOf(',') + 1))
  assert.ok(!html.includes('<script') && !html.includes('<b>'))
  assert.match(html, /&#60;b&#62;No &#38; &#34;disk&#34;/)
  const links = [...html.matchAll(/href="([^"]+)"/g)].map((match) => match[1])
  assert.deepEqual(links.map(readAction), ['retry', 'quit'])
  assert.equal(readAction('https://example.com/retry'), null)
  const starting = decodeURIComponent(startPage())
  assert.match(starting, /role="status"/)
  assert.match(starting, /KanbanShift starts/)
  assert.match(starting, /prefers-reduced-motion/)
})

test('a note of the page is checked again', () => {
  assert.deepEqual(readNote({ title: 'Done', body: '', ticketId: '01ABC' }), { title: 'Done', body: '', ticketId: '01ABC' })
  assert.equal(readNote({ title: 'x'.repeat(5000), body: 'y'.repeat(5000) })?.title.length, 200)
  for (const value of [null, 'text', {}, { title: '', body: '' }, { title: 'a' }, { title: 'a', body: 1 }, { title: 'a', body: 'b', ticketId: '../x' }]) {
    assert.equal(readNote(value), null, JSON.stringify(value))
  }
})
