import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import enCatalog from '../../locales/en.json'
import viCatalog from '../../locales/vi.json'
import type { DesktopLanguage, KanbanShiftDesktop, Language } from '../lib/desktop'
import { initLanguage, resetLanguageForTests } from '../lib/i18n'
import { App } from './App'

vi.mock('../lib/auth', () => ({
  bootstrapAuth: vi.fn(async () => 'authenticated'),
  logout: vi.fn(async () => undefined),
}))

vi.mock('../features/projects/projectApi', () => ({
  listProjects: vi.fn(async () => [
    { id: 'p1', name: 'shop-api', repoPath: '/tmp/shop-api', currentBranch: 'main', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 2 },
  ]),
  getLaunch: vi.fn(async () => ({ pendingProject: null })),
  markProjectOpened: vi.fn(async () => undefined),
  removeProject: vi.fn(async () => undefined),
}))

vi.mock('./AppShell', () => ({
  AppShell: () => <div data-testid="mock-app-shell">Workspace shell</div>,
}))

vi.mock('../lib/realtime', async () => {
  const React = await import('react')
  class FakeRealtime {
    start = vi.fn(async () => undefined)
    stop = vi.fn(async () => undefined)
  }
  return {
    Realtime: FakeRealtime,
    RealtimeContext: React.createContext(null),
    useConnectionStatus: () => 'connected',
  }
})

function stubDesktop(platform: 'win32' | 'darwin', initial: DesktopLanguage) {
  const setLanguage = vi.fn(async (language: Language) => ({ language, ask: false }))
  window.kanbanshiftDesktop = {
    platform,
    version: '0.13.3',
    initialLanguage: initial,
    getLanguage: vi.fn(async () => initial),
    setLanguage,
    getUpdate: vi.fn(async () => ({ state: 'none' as const })),
    checkForUpdate: vi.fn(async () => ({ state: 'none' as const })),
    installUpdate: vi.fn(async () => ({ state: 'none' as const })),
    cancelUpdate: vi.fn(async () => ({ state: 'none' as const })),
    getUpdateMode: vi.fn(async () => 'check' as const),
    setUpdateMode: vi.fn(async (mode) => mode),
    onUpdate: vi.fn(() => () => undefined),
    notify: vi.fn(),
    onOpenTicket: vi.fn(() => () => undefined),
  } satisfies KanbanShiftDesktop
  return { setLanguage }
}

describe('App language gate', () => {
  beforeEach(() => {
    localStorage.clear()
    delete window.kanbanshiftDesktop
    resetLanguageForTests()
  })

  afterEach(() => {
    delete window.kanbanshiftDesktop
    vi.clearAllMocks()
  })

  it('asks for language before the main UI when desktop ask is true (even when a repo already exists)', async () => {
    const { setLanguage } = stubDesktop('darwin', { language: 'en', ask: true })
    initLanguage()

    render(<App />)

    expect(screen.getByRole('heading', { name: enCatalog['language.picker.title'] })).toBeInTheDocument()
    expect(screen.queryByTestId('mock-app-shell')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('radio', { name: viCatalog['language.vi'] }))
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: viCatalog['language.picker.continue'] }))
    })

    await waitFor(() => {
      expect(setLanguage).toHaveBeenCalledWith('vi')
      expect(document.documentElement.lang).toBe('vi')
      expect(screen.getByTestId('mock-app-shell')).toBeInTheDocument()
    })
  })

  it('does not ask on Windows when ask is false', async () => {
    stubDesktop('win32', { language: 'vi', ask: false })
    initLanguage()

    render(<App />)

    expect(screen.queryByRole('heading', { name: enCatalog['language.picker.title'] })).not.toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: viCatalog['language.picker.title'] })).not.toBeInTheDocument()
    expect(await screen.findByTestId('mock-app-shell')).toBeInTheDocument()
    expect(document.documentElement.lang).toBe('vi')
  })

  it('does not ask in a browser when desktop bridge is absent', async () => {
    initLanguage()

    render(<App />)

    expect(screen.queryByRole('heading', { name: enCatalog['language.picker.title'] })).not.toBeInTheDocument()
    expect(await screen.findByTestId('mock-app-shell')).toBeInTheDocument()
    expect(document.documentElement.lang).toBe('en')
  })
})
