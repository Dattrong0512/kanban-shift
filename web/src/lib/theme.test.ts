import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { applyTheme, loadTheme, resolveTheme, subscribeSystemTheme } from './theme'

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
    delete document.documentElement.dataset.theme
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('defaults to warm charcoal dark theme when nothing is stored', () => {
    expect(loadTheme()).toBe('dark')
    vi.stubGlobal('matchMedia', undefined)
    expect(resolveTheme('system')).toBe('dark')
  })

  it('persists and applies light and dark themes via the .dark root class', () => {
    expect(applyTheme('dark')).toBe('dark')
    expect(document.documentElement).toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('dark')
    expect(loadTheme()).toBe('dark')

    expect(applyTheme('light')).toBe('light')
    expect(document.documentElement).not.toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('light')
    expect(loadTheme()).toBe('light')
  })

  it('resolves system theme from prefers-color-scheme and reacts to OS changes', () => {
    const controller = mockMatchMedia(true)

    expect(resolveTheme('system')).toBe('dark')
    expect(applyTheme('system')).toBe('dark')
    expect(document.documentElement).toHaveClass('dark')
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
})
