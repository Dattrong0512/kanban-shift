import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import enCatalog from '../../locales/en.json'
import viCatalog from '../../locales/vi.json'
import type { DesktopLanguage, KanbanShiftDesktop, Language } from '../lib/desktop'
import { changeLanguage, getLanguageState, initLanguage, resetLanguageForTests } from '../lib/i18n'
import { LanguagePicker } from './LanguagePicker'

function stubDesktop(initial: DesktopLanguage, setLanguage?: (lang: Language) => Promise<DesktopLanguage>) {
  const spy = vi.fn(setLanguage ?? (async (language: Language) => ({ language, ask: false })))
  window.kanbanshiftDesktop = {
    platform: 'darwin',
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

describe('LanguagePicker', () => {
  beforeEach(() => {
    localStorage.clear()
    delete window.kanbanshiftDesktop
    resetLanguageForTests()
  })

  afterEach(() => {
    delete window.kanbanshiftDesktop
    vi.restoreAllMocks()
  })

  it('defaults to English, previews Vietnamese without persisting, and persists only on Continue', async () => {
    const { setLanguage } = stubDesktop({ language: 'en', ask: true })
    initLanguage()

    render(<LanguagePicker />)

    expect(screen.getByRole('heading', { name: enCatalog['language.picker.title'] })).toBeInTheDocument()
    const enRadio = screen.getByRole('radio', { name: enCatalog['language.en'] })
    const viRadio = screen.getByRole('radio', { name: viCatalog['language.vi'] })

    expect(enRadio).toHaveAttribute('aria-checked', 'true')
    expect(viRadio).toHaveAttribute('aria-checked', 'false')

    // Selecting Vietnamese previews the picker copy without saving yet.
    fireEvent.click(viRadio)
    expect(viRadio).toHaveAttribute('aria-checked', 'true')
    expect(screen.getByRole('heading', { name: viCatalog['language.picker.title'] })).toBeInTheDocument()
    expect(setLanguage).not.toHaveBeenCalled()
    expect(getLanguageState().ask).toBe(true)

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: viCatalog['language.picker.continue'] }))
    })

    await waitFor(() => {
      expect(setLanguage).toHaveBeenCalledWith('vi')
      expect(getLanguageState()).toEqual({ language: 'vi', ask: false, saveError: null })
      expect(document.documentElement.lang).toBe('vi')
    })
  })

  it('keeps English when confirming the default without calling setLanguage prematurely', async () => {
    const { setLanguage } = stubDesktop({ language: 'en', ask: true })
    initLanguage()

    render(<LanguagePicker />)

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: enCatalog['language.picker.continue'] }))
    })

    expect(setLanguage).toHaveBeenCalledWith('en')
    expect(getLanguageState()).toEqual({ language: 'en', ask: false, saveError: null })
    expect(document.documentElement.lang).toBe('en')
  })

  it('does not overwrite saved language when unmounted before confirming', () => {
    const { setLanguage } = stubDesktop({ language: 'en', ask: true })
    initLanguage()

    const { unmount } = render(<LanguagePicker />)
    fireEvent.click(screen.getByRole('radio', { name: viCatalog['language.vi'] }))
    unmount()

    expect(setLanguage).not.toHaveBeenCalled()
    expect(getLanguageState()).toEqual({ language: 'en', ask: true, saveError: null })
    expect(changeLanguage).toBeTypeOf('function')
  })
})
