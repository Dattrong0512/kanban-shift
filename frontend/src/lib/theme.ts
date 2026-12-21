export type Theme = 'light' | 'dark' | 'system'
export type ResolvedTheme = 'light' | 'dark'

export const DEFAULT_THEME: ResolvedTheme = 'light'
export const THEME_STORAGE_KEY = 'kanbanshift.theme.v2'
const DARK_MEDIA_QUERY = '(prefers-color-scheme: dark)'

function isTheme(value: string | null): value is Theme {
  return value === 'light' || value === 'dark' || value === 'system'
}

function readStoredTheme(): Theme | null {
  try {
    const saved = localStorage.getItem(THEME_STORAGE_KEY)

    if (isTheme(saved)) {
      return saved
    }

    return null
  } catch {
    return null
  }
}

export function loadTheme(): Theme {
  return readStoredTheme() ?? DEFAULT_THEME
}

export function resolveTheme(theme: Theme): ResolvedTheme {
  if (theme === 'dark' || theme === 'light') {
    return theme
  }

  if (typeof window !== 'undefined' && typeof window.matchMedia === 'function') {
    return window.matchMedia(DARK_MEDIA_QUERY).matches ? 'dark' : 'light'
  }

  return DEFAULT_THEME
}

/**
 * Applies `theme` to `document.documentElement`.
 *
 * Persistence rules:
 * - `persist === false`: DOM-only update (never writes to `localStorage`).
 * - `persist === true`: always persists to `localStorage['kanbanshift.theme.v2']`.
 * - `persist === undefined` (backward-compatible default for boot/effect callers):
 *   persists only when choosing a non-default theme or overriding an already-stored v2 preference,
 *   so booting with the default `'light'` theme never stamps `localStorage`.
 */
export function applyTheme(theme: Theme, persist?: boolean): ResolvedTheme {
  const resolved = resolveTheme(theme)
  const root = document.documentElement
  root.classList.toggle('dark', resolved === 'dark')
  root.dataset.theme = theme

  if (persist === false) {
    return resolved
  }

  try {
    const shouldPersist = persist === true || theme !== DEFAULT_THEME || localStorage.getItem(THEME_STORAGE_KEY) !== null

    if (shouldPersist) {
      localStorage.setItem(THEME_STORAGE_KEY, theme)
    }
  } catch {
    /* storage disabled */
  }

  return resolved
}

/** Initializes the root theme on app boot without writing default `'light'` into `localStorage`. */
export function initTheme(): ResolvedTheme {
  return applyTheme(loadTheme(), false)
}

/** Applies and explicitly persists a user-selected theme preference to `localStorage['kanbanshift.theme.v2']`. */
export function setTheme(theme: Theme): ResolvedTheme {
  return applyTheme(theme, true)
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
