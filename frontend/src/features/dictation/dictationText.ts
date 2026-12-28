import { useCallback } from 'react'
import { formatMessage, type Language, type TranslationValues } from '../../lib/i18n'
import { useLanguage } from '../../lib/useLanguage'
import enCatalog from '../../../locales/dictation/en.json'
import viCatalog from '../../../locales/dictation/vi.json'

export type DictationKey = keyof typeof enCatalog

const CATALOGS: Record<Language, Partial<Record<string, string>>> = {
  en: enCatalog,
  vi: viCatalog,
}

export function translateDictation(language: Language, key: DictationKey, values?: TranslationValues): string {
  return formatMessage(enCatalog, CATALOGS[language], key, values)
}

export function useDictationT() {
  const language = useLanguage()
  const t = useCallback(
    (key: DictationKey, values?: TranslationValues) => translateDictation(language, key, values),
    [language],
  )
  return { language, t }
}
