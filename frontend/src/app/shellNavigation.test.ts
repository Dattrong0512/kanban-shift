import { describe, expect, it } from 'vitest'
import {
  ALL_NAV,
  BOTTOM_NAV,
  MEMORY_NAV,
  TOP_NAV,
  isValidView,
  resolveDeepLink,
  resolveInitialView,
} from './shellNavigation'

describe('shellNavigation', () => {
  it('defines exactly 6 primary destinations with Usage and Settings pinned below', () => {
    expect(TOP_NAV.map((item) => item.id)).toEqual(['chat', 'jira', 'board', 'agents'])
    expect(TOP_NAV.map((item) => item.label)).toEqual(['Chat', 'Jira', 'Board', 'Agents'])
    expect(BOTTOM_NAV.map((item) => item.id)).toEqual(['usage', 'settings'])
    expect(BOTTOM_NAV.map((item) => item.label)).toEqual(['Usage', 'Settings'])
    expect(ALL_NAV).toHaveLength(6)
    expect(ALL_NAV.map((item) => item.id)).toEqual(['chat', 'jira', 'board', 'agents', 'usage', 'settings'])
    expect(ALL_NAV.some((item) => item.label.toLowerCase().includes('find'))).toBe(false)
    expect(ALL_NAV.some((item) => item.label.toLowerCase().includes('new session'))).toBe(false)
    expect(ALL_NAV.some((item) => (item.id as string) === 'memory')).toBe(false)
  })

  it('keeps memory as a valid contextual destination', () => {
    expect(MEMORY_NAV.id).toBe('memory')
    expect(isValidView('memory')).toBe(true)
    expect(isValidView('chat')).toBe(true)
    expect(isValidView('teams')).toBe(false)
    expect(isValidView('find')).toBe(false)
    expect(isValidView(null)).toBe(false)
  })

  it('resolves valid query and hash deep links and ignores invalid ones', () => {
    expect(resolveDeepLink({ search: '', hash: '' })).toBeNull()
    expect(resolveDeepLink({ search: '?view=board', hash: '' })).toEqual({
      view: 'board',
      ticketId: null,
      settingsSection: null,
    })
    expect(resolveDeepLink({ search: '?view=MEMORY', hash: '' })).toEqual({
      view: 'memory',
      ticketId: null,
      settingsSection: null,
    })
    expect(resolveDeepLink({ search: '?view=settings&section=jira', hash: '' })).toEqual({
      view: 'settings',
      ticketId: null,
      settingsSection: 'jira',
    })
    expect(resolveDeepLink({ search: '?ticket=t-42', hash: '' })).toEqual({
      view: 'board',
      ticketId: 't-42',
      settingsSection: null,
    })
    expect(resolveDeepLink({ search: '', hash: '#/jira' })).toEqual({
      view: 'jira',
      ticketId: null,
      settingsSection: null,
    })
    expect(resolveDeepLink({ search: '', hash: '#agents' })).toEqual({
      view: 'agents',
      ticketId: null,
      settingsSection: null,
    })
    expect(resolveDeepLink({ search: '', hash: '#/settings/providers' })).toEqual({
      view: 'settings',
      ticketId: null,
      settingsSection: 'providers',
    })
    expect(resolveDeepLink({ search: '', hash: '#/tickets/t-99' })).toEqual({
      view: 'board',
      ticketId: 't-99',
      settingsSection: null,
    })
    expect(resolveDeepLink({ search: '?view=unknown', hash: '' })).toBeNull()
    expect(resolveDeepLink({ search: '', hash: '#/teams' })).toBeNull()
  })

  it('defaults to chat on fresh open and preserves explicit or deep-linked views', () => {
    expect(resolveInitialView(undefined, { search: '', hash: '' })).toBe('chat')
    expect(resolveInitialView(undefined, { search: '?view=unknown', hash: '' })).toBe('chat')
    expect(resolveInitialView(undefined, { search: '?view=board', hash: '' })).toBe('board')
    expect(resolveInitialView(undefined, { search: '', hash: '#/usage' })).toBe('usage')
    expect(resolveInitialView(undefined, { search: '?view=memory', hash: '' })).toBe('memory')
    expect(resolveInitialView('agents', { search: '?view=board', hash: '' })).toBe('agents')
  })
})
