import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { readTerminalTheme } from '../features/agents/terminalTheme'
import {
  applyTheme,
  initTheme,
  loadTheme,
  resolveTheme,
  setTheme,
  subscribeSystemTheme,
  THEME_STORAGE_KEY,
} from './theme'

function mockMatchMedia(initialMatches: boolean) {
  let matches = initialMatches
  const listeners = new Set<() => void>()

  const media = {
    get matches() {
      return matches
    },
    media: '(prefers-color-scheme: dark)',
    onchange: null,
    addEventListener: vi.fn((event: string, listener: () => void) => {
      if (event === 'change') {
        listeners.add(listener)
      }
    }),
    removeEventListener: vi.fn((event: string, listener: () => void) => {
      if (event === 'change') {
        listeners.delete(listener)
      }
    }),
    addListener: vi.fn(),
    removeListener: vi.fn(),
    dispatchEvent: vi.fn(),
  }

  vi.stubGlobal('matchMedia', vi.fn(() => media))

  return {
    media,
    setMatches(next: boolean) {
      matches = next
      for (const listener of listeners) {
        listener()
      }
    },
  }
}

describe('theme', () => {
  beforeEach(() => {
    localStorage.clear()
    document.documentElement.classList.remove('dark')
    document.documentElement.style.cssText = ''
    delete document.documentElement.dataset.theme
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('defaults to light theme when nothing is stored and ignores legacy kanbanshift.theme key', () => {
    localStorage.setItem('kanbanshift.theme', 'dark')
    document.documentElement.classList.add('dark')

    expect(loadTheme()).toBe('light')
    expect(initTheme()).toBe('light')
    expect(document.documentElement).not.toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('light')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBeNull()

    vi.stubGlobal('matchMedia', undefined)
    expect(resolveTheme('system')).toBe('light')
  })

  it('does not stamp localStorage when booting with default light via applyTheme(loadTheme())', () => {
    localStorage.setItem('kanbanshift.theme', 'dark')

    expect(applyTheme(loadTheme())).toBe('light')
    expect(document.documentElement).not.toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('light')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBeNull()
  })

  it('supports explicit persist flag, setTheme, and non-persisting applyTheme', () => {
    expect(applyTheme('dark', false)).toBe('dark')
    expect(document.documentElement).toHaveClass('dark')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBeNull()

    expect(setTheme('light')).toBe('light')
    expect(document.documentElement).not.toHaveClass('dark')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('light')

    expect(setTheme('dark')).toBe('dark')
    expect(document.documentElement).toHaveClass('dark')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('dark')
    expect(loadTheme()).toBe('dark')
  })

  it('persists and applies light and dark themes via the .dark root class', () => {
    expect(applyTheme('dark')).toBe('dark')
    expect(document.documentElement).toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('dark')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('dark')
    expect(loadTheme()).toBe('dark')

    expect(applyTheme('light')).toBe('light')
    expect(document.documentElement).not.toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('light')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('light')
    expect(loadTheme()).toBe('light')
  })

  it('resolves system theme from prefers-color-scheme and reacts to OS changes', () => {
    const controller = mockMatchMedia(true)

    expect(resolveTheme('system')).toBe('dark')
    expect(applyTheme('system')).toBe('dark')
    expect(document.documentElement).toHaveClass('dark')
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('system')
    expect(loadTheme()).toBe('system')

    const unsubscribe = subscribeSystemTheme(() => {
      applyTheme('system')
    })

    controller.setMatches(false)
    expect(document.documentElement).not.toHaveClass('dark')

    controller.setMatches(true)
    expect(document.documentElement).toHaveClass('dark')

    unsubscribe()
    controller.setMatches(false)
    expect(document.documentElement).toHaveClass('dark')
  })

  it('maps live CSS surface and foreground tokens for light and dark terminal themes', () => {
    const root = document.documentElement
    root.style.setProperty('--surface', '#F3F3F1')
    root.style.setProperty('--foreground', '#0F0F0E')
    root.style.setProperty('--text-normal', '#2B2A27')

    const light = readTerminalTheme(root)
    expect(light.background).toBe('#F3F3F1')
    expect(light.foreground).toBe('#0F0F0E')
    expect(light.cursorAccent).toBe('#F3F3F1')

    root.classList.add('dark')
    root.style.setProperty('--surface', '#181818')
    root.style.setProperty('--foreground', '#F5F5F4')
    root.style.setProperty('--text-normal', '#D4D3CE')

    const dark = readTerminalTheme(root)
    expect(dark.background).toBe('#181818')
    expect(dark.foreground).toBe('#F5F5F4')
    expect(dark.black).toBe('#181818')
    expect(dark.white).toBe('#D4D3CE')
    expect(dark.brightWhite).toBe('#F5F5F4')
  })
})
