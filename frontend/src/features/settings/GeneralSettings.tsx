import { useChatFirst, setChatFirst } from '../workspace/workspaceLayoutStore'
import { useEffect, useRef, useState, type FormEvent } from 'react'
import { AlertTriangle, Check, CheckCircle2, FolderGit2, GitBranch, Globe, Loader2, Monitor, Moon, Plus, Sun, Trash2, type LucideIcon } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS } from '../../shared/ui'
import { apiErrorMessage } from '../../lib/api'
import { LANGUAGES, changeLanguage, type TranslationKey } from '../../lib/i18n'
import { useLanguageState, useT } from '../../lib/useLanguage'
import { updateProjectDefaultBaseBranch } from '../projects/projectApi'
import type { Theme } from '../../lib/theme'
import { TerminalChatsCard } from './TerminalChatsCard'
import type { Project } from '../../lib/types'

const THEME_OPTIONS: { id: Theme; labelKey: TranslationKey; descKey: TranslationKey; icon: LucideIcon }[] = [
  { id: 'light', labelKey: 'settings.general.theme.light', descKey: 'settings.general.theme.lightDesc', icon: Sun },
  { id: 'dark', labelKey: 'settings.general.theme.dark', descKey: 'settings.general.theme.darkDesc', icon: Moon },
  { id: 'system', labelKey: 'settings.general.theme.system', descKey: 'settings.general.theme.systemDesc', icon: Monitor },
]

const LANGUAGE_LABEL_KEY = {
  en: 'language.en',
  vi: 'language.vi',
} as const

interface Props {
  theme: Theme
  onThemeChange: (theme: Theme) => void
  projects: Project[]
  currentProjectId: string | null
  onSelectProject?: (id: string) => void
  onAddProject?: () => void
  onRemoveProject?: (id: string) => Promise<void>
  focusProjectsToken?: number
}

/** Settings -> General: workspace appearance (Light/Dark/System), language, and local repository management. */
export function GeneralSettings({
  theme,
  onThemeChange,
  projects,
  currentProjectId,
  onSelectProject,
  onAddProject,
  onRemoveProject,
  focusProjectsToken = 0,
}: Props) {
  const t = useT()
  const { language, saveError: languageSaveError } = useLanguageState()
  const compact = useChatFirst()
  const [confirming, setConfirming] = useState<string | null>(null)
  const [removing, setRemoving] = useState(false)
  const projectsRef = useRef<HTMLElement | null>(null)

  useEffect(() => {
    if (focusProjectsToken > 0 && projectsRef.current) {
      projectsRef.current.focus()
      if (typeof projectsRef.current.scrollIntoView === 'function') {
        projectsRef.current.scrollIntoView({ behavior: 'smooth', block: 'start' })
      }
    }
  }, [focusProjectsToken])

  const confirmRemove = async (id: string) => {
    setRemoving(true)

    try {
      await onRemoveProject?.(id)
    } finally {
      setRemoving(false)
      setConfirming(null)
    }
  }

  return (
    <div className="flex flex-col gap-5">
      <Card as="section" aria-label={t('settings.general.appearance.title')} padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>{t('settings.general.appearance.title')}</CardTitle>
            <p className="text-ui text-muted-foreground">{t('settings.general.appearance.description')}</p>
          </div>
        </CardHeader>
        <div className="@container p-4">
          <label className="mb-4 flex items-center gap-2 text-ui">
            <input type="checkbox" checked={compact} onChange={(e) => setChatFirst(e.target.checked)} />
            {t('settings.general.chatFirst')}
          </label>
          <div role="radiogroup" aria-label={t('settings.general.themeAria')} className="grid gap-3 @[460px]:grid-cols-3">
            {THEME_OPTIONS.map((option) => {
              const selected = theme === option.id
              const Icon = option.icon

              return (
                <button
                  key={option.id}
                  type="button"
                  role="radio"
                  aria-checked={selected}
                  onClick={() => onThemeChange(option.id)}
                  className={`flex min-w-0 cursor-pointer flex-col items-start gap-1.5 rounded-card border p-4 text-left transition-[border-color,background-color,box-shadow] duration-150 ease-out focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring ${
                    selected
                      ? 'border-ring bg-muted'
                      : 'border-border bg-surface hover:bg-muted/60'
                  }`}
                >
                  <span className="inline-flex items-center gap-2 text-ui font-semibold text-foreground">
                    <Icon aria-hidden="true" className={`size-4 ${selected ? 'text-primary' : 'text-muted-foreground'}`} />
                    {t(option.labelKey)}
                  </span>
                  <span className="text-ui text-muted-foreground">{t(option.descKey)}</span>
                </button>
              )
            })}
          </div>
        </div>
      </Card>

      <Card as="section" aria-label={t('language.sectionTitle')} padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>{t('language.sectionTitle')}</CardTitle>
            <p className="text-ui text-muted-foreground">{t('language.sectionDescription')}</p>
          </div>
        </CardHeader>
        <div className="@container flex flex-col gap-3 p-4">
          <div role="radiogroup" aria-label={t('language.label')} className="grid gap-3 @[460px]:grid-cols-2">
            {LANGUAGES.map((lang) => {
              const selected = language === lang
              return (
                <button
                  key={lang}
                  type="button"
                  role="radio"
                  aria-checked={selected}
                  onClick={() => void changeLanguage(lang)}
                  className={`flex min-w-0 cursor-pointer items-center justify-between gap-2 rounded-card border px-4 py-3 text-left text-ui font-medium transition-[border-color,background-color] duration-150 ease-out focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring ${
                    selected
                      ? 'border-ring bg-muted text-foreground'
                      : 'border-border bg-surface text-muted-foreground hover:bg-muted/60 hover:text-foreground'
                  }`}
                >
                  <span className="inline-flex min-w-0 items-center gap-2">
                    <Globe aria-hidden="true" className={`size-4 shrink-0 ${selected ? 'text-primary' : 'text-muted-foreground'}`} />
                    <span className="truncate">{t(LANGUAGE_LABEL_KEY[lang])}</span>
                  </span>
                  {selected && <Check aria-hidden="true" className="size-4 shrink-0 text-primary" />}
                </button>
              )
            })}
          </div>
          {languageSaveError && (
            <p role="alert" className="flex items-center gap-1.5 text-ui text-danger">
              <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
              <span>{languageSaveError}</span>
            </p>
          )}
        </div>
      </Card>

      <TerminalChatsCard />

      <section
        id="settings-projects"
        ref={projectsRef}
        tabIndex={-1}
        aria-label={t('settings.general.projects.title')}
        className="rounded-card border border-border bg-card shadow-card focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring"
      >
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>{t('settings.general.projects.title')}</CardTitle>
            <p className="text-ui text-muted-foreground">{t('settings.general.projects.description')}</p>
          </div>
          {onAddProject && projects.length > 0 && (
            <Button variant="secondary" onClick={onAddProject}>
              <Plus aria-hidden="true" className="size-4" />
              {t('settings.general.projects.add')}
            </Button>
          )}
        </CardHeader>

        <div className="p-4">
          {projects.length === 0 ? (
            <div className="flex flex-col items-start gap-3 py-2">
              <h3 className="font-serif text-heading font-medium leading-tight text-foreground">{t('settings.general.projects.emptyTitle')}</h3>
              <p className="text-ui text-muted-foreground">{t('settings.general.projects.emptyDesc')}</p>
              {onAddProject && (
                <Button variant="primary" onClick={onAddProject}>
                  <Plus aria-hidden="true" className="size-4" />
                  {t('settings.general.projects.add')}
                </Button>
              )}
            </div>
          ) : (
            <ul aria-label={t('settings.general.projects.listAria')} className="flex flex-col gap-2.5">
              {projects.map((p) => {
                const active = p.id === currentProjectId

                return (
                  <li
                    key={p.id}
                    className={`rounded-card border bg-surface p-3.5 transition-colors duration-150 ease-out ${
                      active ? 'border-ring' : 'border-border'
                    }`}
                  >
                    <div className="flex flex-wrap items-center gap-2">
                      <FolderGit2 aria-hidden="true" className={`size-4 shrink-0 ${active ? 'text-primary' : 'text-muted-foreground'}`} />
                      <span className="font-semibold text-foreground">{p.name}</span>
                      {active && (
                        <Chip tone="success" icon={CheckCircle2}>
                          {t('settings.general.projects.active')}
                        </Chip>
                      )}
                      {p.currentBranch && (
                        <span className="inline-flex items-center gap-1 font-mono text-code text-muted-foreground">
                          <GitBranch aria-hidden="true" className="size-3.5" />
                          {p.currentBranch}
                        </span>
                      )}
                      <span className="ml-auto flex items-center gap-2">
                        {!active && onSelectProject && (
                          <Button variant="ghost" onClick={() => onSelectProject(p.id)}>
                            {t('settings.general.projects.switch')}
                          </Button>
                        )}
                        {onRemoveProject && confirming === p.id ? (
                          <span className="inline-flex flex-wrap items-center gap-2">
                            <span className="text-meta text-muted-foreground">{t('settings.general.projects.confirmRemove')}</span>
                            <button
                              type="button"
                              disabled={removing}
                              onClick={() => void confirmRemove(p.id)}
                              className="inline-flex h-9 cursor-pointer items-center rounded-control border border-danger bg-card px-4 text-ui font-medium text-danger shadow-card transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                            >
                              {t('settings.general.projects.remove')}
                            </button>
                            <Button variant="secondary" disabled={removing} onClick={() => setConfirming(null)}>
                              {t('common.cancel')}
                            </Button>
                          </span>
                        ) : (
                          onRemoveProject && (
                            <Button
                              variant="icon"
                              aria-label={t('settings.general.projects.removeAria', { name: p.name })}
                              title={t('settings.general.projects.removeTitle')}
                              onClick={() => setConfirming(p.id)}
                              className="hover:text-danger"
                            >
                              <Trash2 aria-hidden="true" className="size-4" />
                            </Button>
                          )
                        )}
                      </span>
                    </div>
                    <code className="mt-1.5 block truncate font-mono text-code text-muted-foreground">{p.repoPath}</code>
                    <ProjectDefaultBaseRow key={`${p.id}:${p.defaultBaseBranch ?? ''}`} project={p} />
                    {p.inSyncedFolder && (
                      <p className="mt-1.5 inline-flex items-center gap-1.5 text-meta text-warning">
                        <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
                        <span>{t('settings.general.projects.syncedWarning')}</span>
                      </p>
                    )}
                  </li>
                )
              })}
            </ul>
          )}
        </div>
      </section>
    </div>
  )
}

function ProjectDefaultBaseRow({ project }: { project: Project }) {
  const t = useT()
  const [value, setValue] = useState(project.defaultBaseBranch ?? '')
  const [savedValue, setSavedValue] = useState(project.defaultBaseBranch ?? '')
  const [saving, setSaving] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  const dirty = value.trim() !== savedValue.trim()

  const handleSave = async (event: FormEvent) => {
    event.preventDefault()

    if (saving) {
      return
    }

    setSaving(true)
    setError(null)
    setNotice(null)

    try {
      const updated = await updateProjectDefaultBaseBranch(project.id, value.trim() || null)
      const persisted = updated.defaultBaseBranch ?? ''
      setValue(persisted)
      setSavedValue(persisted)
      setNotice(persisted ? t('settings.general.projects.defaultBaseSet', { branch: persisted }) : t('settings.general.projects.defaultBaseAuto'))
    } catch (err) {
      setError(apiErrorMessage(err, t('settings.general.projects.defaultBaseError')))
    } finally {
      setSaving(false)
    }
  }

  return (
    <form onSubmit={(event) => void handleSave(event)} className="mt-2.5 flex flex-col gap-1 border-t border-border/60 pt-2.5">
      <div className="flex flex-wrap items-end gap-2">
        <label htmlFor={`project-base-${project.id}`} className="flex min-w-0 flex-1 flex-col gap-1 text-meta text-muted-foreground">
          <span>{t('settings.general.projects.defaultBaseLabel')}</span>
          <input
            id={`project-base-${project.id}`}
            type="text"
            value={value}
            disabled={saving}
            spellCheck={false}
            placeholder={t('settings.general.projects.defaultBasePlaceholder')}
            onChange={(event) => {
              setValue(event.target.value)
              setNotice(null)
              setError(null)
            }}
            className={`${FIELD_INPUT_CLASS} h-8 font-mono text-code`}
          />
        </label>
        <Button variant="secondary" type="submit" disabled={saving || !dirty} className="h-8 px-3 text-meta">
          {saving ? <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" /> : null}
          <span>{t('common.save')}</span>
        </Button>
      </div>
      {notice && (
        <p role="status" className="text-meta text-success">
          {notice}
        </p>
      )}
      {error && (
        <p role="alert" className="text-meta text-danger">
          {error}
        </p>
      )}
    </form>
  )
}
