export type Theme = 'light' | 'dark' | 'system'
export type ResolvedTheme = 'light' | 'dark'

const KEY = 'kanbanshift.theme'
const DARK_MEDIA_QUERY = '(prefers-color-scheme: dark)'

export function loadTheme(): Theme {
  try {
    const saved = localStorage.getItem(KEY)

    if (saved === 'light' || saved === 'dark' || saved === 'system') {
      return saved
    }

    return 'light'
  } catch {
    return 'light'
  }
}

export function resolveTheme(theme: Theme): ResolvedTheme {
  if (theme === 'dark' || theme === 'light') {
    return theme
  }

  if (typeof window !== 'undefined' && typeof window.matchMedia === 'function') {
    return window.matchMedia(DARK_MEDIA_QUERY).matches ? 'dark' : 'light'
  }

  return 'light'
}

export function applyTheme(theme: Theme): ResolvedTheme {
  const resolved = resolveTheme(theme)
  const root = document.documentElement
  root.classList.toggle('dark', resolved === 'dark')
  root.dataset.theme = theme

  try {
    localStorage.setItem(KEY, theme)
  } catch {
    /* storage disabled */
  }

  return resolved
}

export function subscribeSystemTheme(onChange: () => void): () => void {
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') {
    return () => undefined
  }

  const media = window.matchMedia(DARK_MEDIA_QUERY)
  const listener = () => {
    onChange()
  }

  if (typeof media.addEventListener === 'function') {
    media.addEventListener('change', listener)
    return () => {
      media.removeEventListener('change', listener)
    }
  }

  return () => undefined
}
