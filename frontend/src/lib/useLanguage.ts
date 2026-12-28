import { useCallback } from 'react'
import {
  languageStore,
  translate,
  type Language,
  type LanguageState,
  type TranslationKey,
  type TranslationValues,
} from './i18n'
import { useStore } from './store'

export type TranslateFn = (key: TranslationKey, values?: TranslationValues) => string

export function useLanguage(): Language {
  return useStore(languageStore, (state) => state.language)
}

export function useLanguageState(): LanguageState {
  return useStore(languageStore, (state) => state)
}

export function useT(): TranslateFn {
  const language = useLanguage()
  return useCallback((key: TranslationKey, values?: TranslationValues) => translate(language, key, values), [language])
}
