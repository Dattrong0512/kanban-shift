import enCatalog from '../../locales/en.json'
import viCatalog from '../../locales/vi.json'
import { LANGUAGES, desktop, type DesktopLanguage, type Language } from './desktop'
import { createStore } from './store'

export { LANGUAGES, type Language }

export type TranslationKey = keyof typeof enCatalog
export type TranslationValues = Record<string, string | number>

export interface LanguageState {
  language: Language
  ask: boolean
  saveError: string | null
}

export const LANGUAGE_STORAGE_KEY = 'kanbanshift.language'
export const DEFAULT_LANGUAGE: Language = 'en'

const CATALOGS: Record<Language, Partial<Record<string, string>>> = {
  en: enCatalog,
  vi: viCatalog,
}

const PLACEHOLDER_RE = /\{(\w+)\}/g

export function isLanguage(value: unknown): value is Language {
  return (LANGUAGES as readonly unknown[]).includes(value)
}

export function extractPlaceholders(template: string): string[] {
  const names = new Set<string>()
  let match: RegExpExecArray | null
  PLACEHOLDER_RE.lastIndex = 0

  while ((match = PLACEHOLDER_RE.exec(template)) !== null) {
    if (match[1]) {
      names.add(match[1])
    }
  }

  return [...names].sort()
}

/** Compares a translated catalog against the English reference catalog for key and placeholder parity. */
export function findCatalogIssues(
  reference: Readonly<Record<string, string>>,
  candidate: Readonly<Record<string, string>>,
): string[] {
  const issues: string[] = []

  for (const key of Object.keys(reference)) {
    if (!Object.prototype.hasOwnProperty.call(candidate, key)) {
      issues.push(`missing key: ${key}`)
      continue
    }

    const translated = candidate[key]

    if (typeof translated !== 'string' || translated.trim().length === 0) {
      issues.push(`empty translation: ${key}`)
      continue
    }

    const expectedVars = extractPlaceholders(reference[key] ?? '')
    const actualVars = extractPlaceholders(translated)

    if (expectedVars.join(',') !== actualVars.join(',')) {
      issues.push(`placeholder mismatch on ${key}: expected [${expectedVars.join(', ')}], got [${actualVars.join(', ')}]`)
    }
  }

  for (const key of Object.keys(candidate)) {
    if (!Object.prototype.hasOwnProperty.call(reference, key)) {
      issues.push(`extra key: ${key}`)
    }
  }

  return issues
}

export function formatMessage(
  reference: Readonly<Record<string, string>>,
  candidate: Readonly<Record<string, string | undefined>>,
  key: string,
  values?: TranslationValues,
): string {
  const template = candidate[key] ?? reference[key] ?? key

  if (!values) {
    return template
  }

  return template.replace(/\{(\w+)\}/g, (placeholder, name: string) => {
    return Object.prototype.hasOwnProperty.call(values, name) ? String(values[name]) : placeholder
  })
}

export function translate(language: Language, key: TranslationKey, values?: TranslationValues): string {
  return formatMessage(enCatalog, CATALOGS[language], key, values)
}

function readStoredLanguage(): Language | null {
  try {
    const saved = localStorage.getItem(LANGUAGE_STORAGE_KEY)
    return isLanguage(saved) ? saved : null
  } catch {
    return null
  }
}

function applyDocumentLanguage(language: Language): void {
  if (typeof document !== 'undefined' && document.documentElement) {
    document.documentElement.lang = language
  }
}

function resolveInitialLanguageState(): LanguageState {
  const app = typeof window !== 'undefined' ? desktop() : null

  if (app) {
    const initial: Partial<DesktopLanguage> | undefined = app.initialLanguage
    const language = initial && isLanguage(initial.language) ? initial.language : DEFAULT_LANGUAGE
    return {
      language,
      ask: Boolean(initial?.ask),
      saveError: null,
    }
  }

  return {
    language: readStoredLanguage() ?? DEFAULT_LANGUAGE,
    ask: false,
    saveError: null,
  }
}

export const languageStore = createStore<LanguageState>({
  language: DEFAULT_LANGUAGE,
  ask: false,
  saveError: null,
})

export function getLanguageState(): LanguageState {
  return languageStore.getState()
}

export function t(key: TranslationKey, values?: TranslationValues): string {
  return translate(languageStore.getState().language, key, values)
}

/** Reads the initial language synchronously from desktop preload (or localStorage in a browser) and updates document lang. */
export function initLanguage(): LanguageState {
  const state = resolveInitialLanguageState()
  languageStore.setState(state)
  applyDocumentLanguage(state.language)
  return state
}

/**
 * Switches language live with zero reload and zero backend mutation.
 * In desktop mode, persists via IPC so the app shell, menus, and future launches match.
 * In browser mode, persists to localStorage.
 */
export async function changeLanguage(language: Language): Promise<LanguageState> {
  if (!isLanguage(language)) {
    return languageStore.getState()
  }

  const next: LanguageState = { language, ask: false, saveError: null }
  languageStore.setState(next)
  applyDocumentLanguage(language)

  const app = typeof window !== 'undefined' ? desktop() : null

  if (app && typeof app.setLanguage === 'function') {
    try {
      const saved = await app.setLanguage(language)
      const confirmed: LanguageState = {
        language: isLanguage(saved?.language) ? saved.language : language,
        ask: Boolean(saved?.ask),
        saveError: null,
      }
      languageStore.setState(confirmed)
      applyDocumentLanguage(confirmed.language)
      return confirmed
    } catch {
      const failed: LanguageState = {
        language,
        ask: false,
        saveError: translate(language, 'language.saveError'),
      }
      languageStore.setState(failed)
      return failed
    }
  }

  try {
    localStorage.setItem(LANGUAGE_STORAGE_KEY, language)
  } catch {
    /* storage disabled */
  }

  return next
}

/** Resets in-memory state for test isolation. */
export function resetLanguageForTests(): void {
  const initial: LanguageState = {
    language: DEFAULT_LANGUAGE,
    ask: false,
    saveError: null,
  }
  languageStore.setState(initial)
  applyDocumentLanguage(initial.language)
}
