import type { Language } from './contract'
import en from './locales/en.json'
import vi from './locales/vi.json'

export type TextKey = keyof typeof en
export type Values = Record<string, string | number>

// Text from somewhere else, such as the backend, is a plain string and stays as it is.
export type Text = string | { key: TextKey; values?: Values }

const TEXTS: Record<Language, Partial<Record<TextKey, string>>> = { en, vi }

export const text = (key: TextKey, values?: Values): Text => ({ key, values })

export const translate = (language: Language, key: TextKey, values?: Values): string => format(TEXTS[language], key, values)

export const say = (language: Language, value: Text): string => (typeof value === 'string' ? value : translate(language, value.key, value.values))

// A missing translation is English.
export function format(texts: Partial<Record<TextKey, string>>, key: TextKey, values: Values = {}): string {
  return (texts[key] ?? en[key]).replace(/\{(\w+)\}/g, (place, name: string) => String(values[name] ?? place))
}
