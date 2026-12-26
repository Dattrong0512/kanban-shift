import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { Player, type Entry, type Recording } from './player'

const AT = 1_790_000_000_000

const recording: Recording = {
  at: AT,
  bodies: ['{"column":"backlog"}', '{"ok":true}', `[{"type":"Changed","at":${AT + 100}}]`, '{"column":"explain"}', '{"usage":1}'],
  entries: [
    { at: AT - 20, kind: 'get', url: '/api/ticket', status: 200, body: 0 },
    { at: AT - 10, kind: 'send', url: '/api/opened', method: 'POST', status: 204, body: -1 },
    { at: AT, kind: 'start' },
    { at: AT + 10, kind: 'send', url: '/api/start', method: 'POST', status: 200, body: 1 },
    { at: AT + 100, kind: 'live', target: 'events', body: 2 },
    { at: AT + 120, kind: 'get', url: '/api/ticket', status: 200, body: 3 },
    { at: AT + 130, kind: 'get', url: '/api/usage?days=7', status: 200, body: 4 },
  ] satisfies Entry[],
}

beforeEach(() => vi.useFakeTimers({ now: AT + 5000 }))
afterEach(() => vi.useRealTimers())

it('answers like the server did at that moment, and moves on only when the visitor acts', () => {
  const live = vi.fn()
  const player = new Player(recording, live)
  vi.runAllTimers()
  expect(player.get('/api/ticket')?.body).toBe('{"column":"backlog"}')
  expect(player.send('POST', '/api/other')).toBeNull()
  expect(live).not.toHaveBeenCalled()

  expect(player.send('POST', '/api/start')).toEqual({ status: 200, body: '{"ok":true}' })
  expect(player.get('/api/ticket')?.body).toBe('{"column":"backlog"}')
  vi.runAllTimers()
  // The event came 90 ms after the click, and it says that it happened just now.
  expect(live).toHaveBeenCalledWith('events', [{ type: 'Changed', at: AT + 5090 }])
  expect(player.get('/api/ticket')?.body).toBe('{"column":"explain"}')
})

it('repeats harmless earlier requests and ignores other query values', () => {
  const player = new Player(recording, vi.fn())
  expect(player.send('POST', '/api/opened')).toEqual({ status: 204, body: '' })
  expect(player.get('/api/usage?days=30')?.body).toBe('{"usage":1}')
  expect(player.get('/api/unknown')).toBeNull()
})

it('never answers for one folder with another one', () => {
  const root: Entry = { at: AT - 5, kind: 'get', url: '/api/files?path=', status: 200, body: 4 }
  const player = new Player({ ...recording, entries: [root, ...recording.entries] }, vi.fn())
  expect(player.get('/api/files?path=')?.body).toBe('{"usage":1}')
  expect(player.get('/api/files?path=src')).toBeNull()
})
