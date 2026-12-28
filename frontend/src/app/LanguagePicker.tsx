import { useState, type KeyboardEvent } from 'react'
import { Check, Globe } from 'lucide-react'
import { Button } from '../shared/ui/Button'
import { Card } from '../shared/ui/Card'
import { LANGUAGES, translate, changeLanguage, type Language } from '../lib/i18n'
import { useLanguage } from '../lib/useLanguage'

const OPTION_LABEL_KEY = {
  en: 'language.en',
  vi: 'language.vi',
} as const

/**
 * First-run language chooser shown only on macOS when desktop reports `initialLanguage.ask === true`.
 * Selecting an option previews the dialog copy; nothing is persisted until the user clicks Continue.
 */
export function LanguagePicker() {
  const initialLanguage = useLanguage()
  const [selected, setSelected] = useState<Language>(initialLanguage)
  const [saving, setSaving] = useState(false)

  const previewT = (key: Parameters<typeof translate>[1]) => translate(selected, key)

  const handleRadioKeyDown = (event: KeyboardEvent<HTMLButtonElement>, index: number) => {
    if (event.key !== 'ArrowRight' && event.key !== 'ArrowDown' && event.key !== 'ArrowLeft' && event.key !== 'ArrowUp') {
      return
    }

    event.preventDefault()
    const delta = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : -1
    const nextIndex = (index + delta + LANGUAGES.length) % LANGUAGES.length
    const nextLanguage = LANGUAGES[nextIndex]

    if (nextLanguage) {
      setSelected(nextLanguage)
    }
  }

  const handleContinue = async () => {
    if (saving) {
      return
    }

    setSaving(true)

    try {
      await changeLanguage(selected)
    } finally {
      setSaving(false)
    }
  }

  return (
    <main className="flex h-full items-center justify-center overflow-y-auto p-6">
      <Card as="section" aria-labelledby="language-picker-title" padding="none" className="w-full max-w-[460px] bg-surface p-6 sm:p-8">
        <div className="flex flex-col gap-6">
          <header className="flex items-start gap-3">
            <span className="mt-0.5 inline-flex size-9 shrink-0 items-center justify-center rounded-control border border-border bg-card text-primary">
              <Globe aria-hidden="true" className="size-4" strokeWidth={1.75} />
            </span>
            <div className="flex min-w-0 flex-1 flex-col gap-1">
              <h1 id="language-picker-title" className="font-serif text-heading font-medium leading-tight text-foreground">
                {previewT('language.picker.title')}
              </h1>
              <p className="text-ui text-muted-foreground">{previewT('language.picker.description')}</p>
            </div>
          </header>

          <div role="radiogroup" aria-label={previewT('language.picker.groupLabel')} className="grid grid-cols-1 gap-2.5 sm:grid-cols-2">
            {LANGUAGES.map((lang, index) => {
              const checked = selected === lang
              return (
                <button
                  key={lang}
                  type="button"
                  role="radio"
                  aria-checked={checked}
                  disabled={saving}
                  onClick={() => setSelected(lang)}
                  onKeyDown={(event) => handleRadioKeyDown(event, index)}
                  className={`flex min-h-12 cursor-pointer items-center justify-between gap-2 rounded-card border px-4 py-3 text-left text-ui font-medium transition-colors duration-150 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring disabled:cursor-not-allowed disabled:opacity-50 ${
                    checked
                      ? 'border-ring bg-muted text-foreground'
                      : 'border-border bg-card text-muted-foreground hover:bg-muted/60 hover:text-foreground'
                  }`}
                >
                  <span className="min-w-0 break-words">{previewT(OPTION_LABEL_KEY[lang])}</span>
                  {checked && <Check aria-hidden="true" className="size-4 shrink-0 text-primary" />}
                </button>
              )
            })}
          </div>

          <footer className="flex justify-end border-t border-border pt-4">
            <Button variant="primary" disabled={saving} onClick={() => void handleContinue()}>
              {previewT('language.picker.continue')}
            </Button>
          </footer>
        </div>
      </Card>
    </main>
  )
}
