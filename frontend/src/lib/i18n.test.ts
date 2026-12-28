import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import enCatalog from '../../locales/en.json'
import viCatalog from '../../locales/vi.json'
import type { DesktopLanguage, KanbanShiftDesktop, Language } from './desktop'
import {
  LANGUAGE_STORAGE_KEY,
  changeLanguage,
  findCatalogIssues,
  formatMessage,
  getLanguageState,
  initLanguage,
  resetLanguageForTests,
  t,
} from './i18n'

function mockDesktop(initial: DesktopLanguage, setLanguage?: (lang: Language) => Promise<DesktopLanguage>) {
  const spy = vi.fn(setLanguage ?? (async (language: Language) => ({ language, ask: false })))
  window.kanbanshiftDesktop = {
    platform: 'win32',
    version: '0.13.3',
    initialLanguage: initial,
    getLanguage: vi.fn(async () => initial),
    setLanguage: spy,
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
  return { setLanguage: spy }
}

describe('i18n catalogs', () => {
  it('keeps en.json and vi.json in strict key and interpolation parity', () => {
    const issues = findCatalogIssues(enCatalog, viCatalog)
    expect(issues).toEqual([])
  })

  it('detects missing keys, extra keys, empty values, and interpolation mismatches', () => {
    const reference = {
      greeting: 'Hello {name}',
      status: 'Ready ({count})',
      plain: 'OK',
    }
    const broken = {
      greeting: 'Hi {user}',
      extra: 'Unexpected',
      plain: '   ',
    }

    const issues = findCatalogIssues(reference, broken)
    expect(issues).toEqual([
      'placeholder mismatch on greeting: expected [name], got [user]',
      'missing key: status',
      'empty translation: plain',
      'extra key: extra',
    ])
  })

  it('falls back to English when a key is missing in the target catalog', () => {
    const en = { greeting: 'Hello {name}' }
    const partial: Record<string, string> = {}

    expect(formatMessage(en, partial, 'greeting', { name: 'Ada' })).toBe('Hello Ada')
    expect(formatMessage(en, { greeting: 'Xin {name}' }, 'greeting', { name: 'Ada' })).toBe('Xin Ada')
    expect(formatMessage(en, partial, 'greeting')).toBe('Hello {name}')
  })

  it('falls back to the key name when a runtime lookup targets an unknown key', () => {
    expect(t('does.not.exist' as keyof typeof enCatalog)).toBe('does.not.exist')
  })
})

describe('i18n runtime state', () => {
  beforeEach(() => {
    localStorage.clear()
    delete window.kanbanshiftDesktop
    document.documentElement.lang = 'en'
    resetLanguageForTests()
  })

  afterEach(() => {
    delete window.kanbanshiftDesktop
    vi.restoreAllMocks()
  })

  it('defaults to English in a browser without asking and sets document.documentElement.lang', () => {
    const state = initLanguage()
    expect(state).toEqual({ language: 'en', ask: false, saveError: null })
    expect(document.documentElement.lang).toBe('en')
    expect(t('nav.settings')).toBe('Settings')
  })

  it('restores saved language from localStorage in browser mode and ignores invalid values', () => {
    localStorage.setItem(LANGUAGE_STORAGE_KEY, 'vi')
    expect(initLanguage()).toEqual({ language: 'vi', ask: false, saveError: null })
    expect(document.documentElement.lang).toBe('vi')
    expect(t('nav.settings')).toBe(viCatalog['nav.settings'])

    localStorage.setItem(LANGUAGE_STORAGE_KEY, 'fr')
    expect(initLanguage()).toEqual({ language: 'en', ask: false, saveError: null })
    expect(document.documentElement.lang).toBe('en')
  })

  it('reads desktop initialLanguage synchronously and prefers it over stale localStorage', () => {
    localStorage.setItem(LANGUAGE_STORAGE_KEY, 'vi')
    mockDesktop({ language: 'en', ask: false })

    const state = initLanguage()
    expect(state).toEqual({ language: 'en', ask: false, saveError: null })
    expect(document.documentElement.lang).toBe('en')
  })

  it('exposes ask=true only when desktop requests the first-run language choice', () => {
    mockDesktop({ language: 'en', ask: true })
    expect(initLanguage()).toEqual({ language: 'en', ask: true, saveError: null })
    expect(document.documentElement.lang).toBe('en')
  })

  it('handles legacy desktop mocks missing initialLanguage safely', () => {
    window.kanbanshiftDesktop = {
      platform: 'win32',
      version: '0.10.0',
    } as unknown as KanbanShiftDesktop

    expect(initLanguage()).toEqual({ language: 'en', ask: false, saveError: null })
  })

  it('persists live changes via desktop setLanguage without touching localStorage or reloading', async () => {
    const { setLanguage } = mockDesktop({ language: 'en', ask: true })
    initLanguage()

    await changeLanguage('vi')

    expect(setLanguage).toHaveBeenCalledWith('vi')
    expect(getLanguageState()).toEqual({ language: 'vi', ask: false, saveError: null })
    expect(document.documentElement.lang).toBe('vi')
    expect(t('nav.settings')).toBe(viCatalog['nav.settings'])
    expect(localStorage.getItem(LANGUAGE_STORAGE_KEY)).toBeNull()
  })

  it('applies the chosen language for the session and surfaces a localized saveError when desktop save fails', async () => {
    mockDesktop({ language: 'en', ask: false }, async () => {
      throw new Error('disk full')
    })
    initLanguage()

    await changeLanguage('vi')

    expect(getLanguageState().language).toBe('vi')
    expect(getLanguageState().ask).toBe(false)
    expect(getLanguageState().saveError).toBe(viCatalog['language.saveError'])
    expect(document.documentElement.lang).toBe('vi')
  })

  it('persists live changes to localStorage when running in a browser', async () => {
    initLanguage()
    await changeLanguage('vi')

    expect(localStorage.getItem(LANGUAGE_STORAGE_KEY)).toBe('vi')
    expect(getLanguageState()).toEqual({ language: 'vi', ask: false, saveError: null })
    expect(document.documentElement.lang).toBe('vi')
  })
})
