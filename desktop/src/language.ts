import { readFileSync, writeFileSync } from 'node:fs'
import { LANGUAGES, type DesktopLanguage, type Language } from './contract'

// In the data folder of the user, with nothing but "en" or "vi" inside. The Windows installer writes it after its question (build/installer.nsh).
export const LANGUAGE_FILE = 'language.txt'

export const isLanguage = (value: unknown): value is Language => (LANGUAGES as readonly unknown[]).includes(value)

export class LanguageSetting {
  private saved: Language | null

  constructor(
    private readonly file: string,
    private readonly platform: NodeJS.Platform
  ) {
    this.saved = readLanguage(file)
  }

  // Only macOS has no installer that could ask. A silent install on Windows is English.
  get current(): DesktopLanguage {
    return { language: this.saved ?? 'en', ask: this.saved === null && this.platform === 'darwin' }
  }

  set(language: Language): DesktopLanguage {
    this.saved = language
    try {
      writeFileSync(this.file, language)
    } catch {
      // The language counts until the app ends.
    }

    return this.current
  }
}

function readLanguage(file: string): Language | null {
  try {
    const value = readFileSync(file, 'utf8')
    return isLanguage(value) ? value : null
  } catch {
    return null
  }
}
