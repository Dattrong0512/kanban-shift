import { useCallback, useEffect, useId, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import {
  CheckCircle2,
  Download,
  FolderKanban,
  Link2,
  Loader2,
  Pencil,
  RefreshCw,
  XCircle,
} from 'lucide-react'
import { Button, Card, CardHeader, Chip, FIELD_INPUT_CLASS, Field } from '../../components'
import { ApiError, apiErrorMessage, isReauthError } from '../../lib/api'
import {
  getJiraBoardSource,
  importTickets,
  listJiraProjects,
  previewJiraBoardSource,
  resolveJiraBoardSource,
  saveJiraBoardSource,
  type BoardSourceIssueSummary,
  type BoardSourceView,
  type ImportResult,
  type JiraBoardSource,
  type JiraVisibleProject,
} from '../../lib/jira'
import { ImportSummary } from './ImportSummary'

const BOARD_VIEWS: readonly { id: BoardSourceView; label: string }[] = [
  { id: 'activeSprint', label: 'Active sprint' },
  { id: 'backlog', label: 'Backlog' },
  { id: 'openIssues', label: 'Open issues' },
]

const VIEW_LABEL: Record<BoardSourceView, string> = {
  activeSprint: 'Active sprint',
  backlog: 'Backlog',
  openIssues: 'Open issues',
}

const GENERIC_LINK_PLACEHOLDER = 'https://your-site.atlassian.net/jira/software/c/projects/ABC/boards/12'

function BoardViewSegmentedControl({
  value,
  disabled,
  onChange,
}: {
  value: BoardSourceView
  disabled: boolean
  onChange: (next: BoardSourceView) => void
}) {
  return (
    <div
      role="group"
      aria-label="Board view"
      className="inline-flex flex-wrap items-center gap-1 rounded-pill border border-border bg-surface p-1"
    >
      {BOARD_VIEWS.map((option) => {
        const pressed = value === option.id

        return (
          <button
            key={option.id}
            type="button"
            aria-pressed={pressed}
            disabled={disabled}
            onClick={() => onChange(option.id)}
            className={`h-8 cursor-pointer rounded-pill px-3 text-[13px] font-medium transition-colors duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50 ${
              pressed ? 'bg-primary text-primary-foreground shadow-card' : 'text-muted-foreground hover:bg-muted hover:text-foreground'
            }`}
          >
            {option.label}
          </button>
        )
      })}
    </div>
  )
}

function parseHost(rawUrl: string): string | null {
  const trimmed = rawUrl.trim()

  if (trimmed.length === 0) {
    return null
  }

  const withScheme = trimmed.includes('://') ? trimmed : `https://${trimmed}`

  try {
    const parsed = new URL(withScheme)

    if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
      return null
    }

    return parsed.host.toLowerCase()
  } catch {
    return null
  }
}

/** Validates the pasted Jira URL and checks its host against the connected Jira site before any network request. */
function validateJiraLinkHost(rawUrl: string, connectedSiteUrl: string | null): string | null {
  const trimmed = rawUrl.trim()

  let parsed: URL

  try {
    parsed = new URL(trimmed)
  } catch {
    return `Enter a valid Jira URL, for example ${GENERIC_LINK_PLACEHOLDER}.`
  }

  if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
    return `Enter a valid Jira URL, for example ${GENERIC_LINK_PLACEHOLDER}.`
  }

  if (connectedSiteUrl) {
    const expectedHost = parseHost(connectedSiteUrl)
    const actualHost = parsed.host.toLowerCase()

    if (expectedHost && actualHost !== expectedHost) {
      return `This link points to a different Jira site (${actualHost}). Paste a link from ${expectedHost}.`
    }
  }

  return null
}

function isValidBoardSource(value: unknown): value is JiraBoardSource {
  if (!value || typeof value !== 'object') {
    return false
  }

  const candidate = value as Partial<JiraBoardSource>
  return (
    typeof candidate.projectKey === 'string' &&
    candidate.projectKey.trim().length > 0 &&
    (candidate.view === 'activeSprint' || candidate.view === 'backlog' || candidate.view === 'openIssues')
  )
}

function isVisibleProjectList(value: unknown): value is JiraVisibleProject[] {
  return (
    Array.isArray(value) &&
    value.every((item) => item !== null && typeof item === 'object' && typeof (item as JiraVisibleProject).key === 'string')
  )
}

export interface BoardSourceCardProps {
  projectId: string
  siteUrl: string | null
  defaultProjectKey?: string | null
  importedKeys: ReadonlySet<string>
  onOpenTicket?: (ticketId: string) => void
  onReauthRequired: () => void
  focusToken?: number
}

/** Board-first Jira ticket picker and preview/import card. */
export function BoardSourceCard({
  projectId,
  siteUrl,
  defaultProjectKey = null,
  importedKeys,
  onOpenTicket,
  onReauthRequired,
  focusToken = 0,
}: BoardSourceCardProps) {
  const headingRef = useRef<HTMLHeadingElement | null>(null)
  const mountedRef = useRef(true)
  const previewSeqRef = useRef(0)
  const importedKeysRef = useRef(importedKeys)
  const locallyImportedRef = useRef<ReadonlySet<string>>(new Set())

  const [sourceLoading, setSourceLoading] = useState(true)
  const [savedSource, setSavedSource] = useState<JiraBoardSource | null>(null)
  const [editing, setEditing] = useState(false)

  const [projectsStatus, setProjectsStatus] = useState<'loading' | 'ready' | 'unavailable'>('loading')
  const [projects, setProjects] = useState<JiraVisibleProject[]>([])
  const [projectsUnavailableReason, setProjectsUnavailableReason] = useState<string | null>(null)
  const [projectFilter, setProjectFilter] = useState('')
  const [projectKeyDraft, setProjectKeyDraft] = useState<string | null>(null)
  const [view, setView] = useState<BoardSourceView>('activeSprint')

  const [linkInput, setLinkInput] = useState('')
  const [resolvedSourceUrl, setResolvedSourceUrl] = useState<string | null>(null)
  const [linkError, setLinkError] = useState<string | null>(null)
  const [linkNotice, setLinkNotice] = useState<string | null>(null)

  const [previewIssues, setPreviewIssues] = useState<BoardSourceIssueSummary[] | null>(null)
  const [nextPageToken, setNextPageToken] = useState<string | null>(null)
  const [isLast, setIsLast] = useState(true)
  const [selected, setSelected] = useState<ReadonlySet<string>>(() => new Set())
  const [locallyImportedKeys, setLocallyImportedKeys] = useState<ReadonlySet<string>>(() => new Set())
  const [busy, setBusy] = useState<'resolve' | 'load' | 'preview' | 'more' | 'import' | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [importResults, setImportResults] = useState<ImportResult[] | null>(null)

  const projectFilterId = useId()

  useEffect(() => {
    importedKeysRef.current = importedKeys
  }, [importedKeys])

  useEffect(() => {
    locallyImportedRef.current = locallyImportedKeys
  }, [locallyImportedKeys])

  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
    }
  }, [])

  useEffect(() => {
    if (focusToken > 0 && headingRef.current) {
      headingRef.current.focus()

      if (typeof headingRef.current.scrollIntoView === 'function') {
        headingRef.current.scrollIntoView({ behavior: 'smooth', block: 'start' })
      }
    }
  }, [focusToken])

  const fetchPreview = useCallback(
    async (cursor: string | null, mode: 'preview' | 'more' | 'load') => {
      const seq = previewSeqRef.current + 1
      previewSeqRef.current = seq

      if (mode !== 'load') {
        setBusy(mode)
      }

      setFailure(null)

      if (cursor === null) {
        setImportResults(null)
      }

      try {
        const page = await previewJiraBoardSource(projectId, cursor)

        if (!mountedRef.current || seq !== previewSeqRef.current) {
          return
        }

        const alreadyImported = importedKeysRef.current
        const locallyImported = locallyImportedRef.current
        const incoming = Array.isArray(page.issues) ? page.issues : []

        if (cursor === null) {
          setLocallyImportedKeys(new Set())
          setPreviewIssues(incoming)
          const initialSelected = new Set<string>()

          for (const issue of incoming) {
            if (!issue.alreadyOnBoard && !alreadyImported.has(issue.key)) {
              initialSelected.add(issue.key)
            }
          }

          setSelected(initialSelected)
        } else {
          setPreviewIssues((prev) => {
            const existing = prev ?? []
            const seen = new Set(existing.map((item) => item.key))
            const uniqueNew = incoming.filter((item) => !seen.has(item.key))
            return [...existing, ...uniqueNew]
          })

          setSelected((prev) => {
            const next = new Set(prev)

            for (const issue of incoming) {
              if (!issue.alreadyOnBoard && !alreadyImported.has(issue.key) && !locallyImported.has(issue.key)) {
                next.add(issue.key)
              }
            }

            return next
          })
        }

        setNextPageToken(page.isLast ? null : page.nextPageToken)
        setIsLast(page.isLast || !page.nextPageToken)
      } catch (err) {
        if (!mountedRef.current || seq !== previewSeqRef.current) {
          return
        }

        if (isReauthError(err)) {
          onReauthRequired()
        }

        setFailure(apiErrorMessage(err, 'Could not load tickets from this board source.'))
      } finally {
        if (mountedRef.current && seq === previewSeqRef.current) {
          setBusy(null)
        }
      }
    },
    [projectId, onReauthRequired],
  )

  useEffect(() => {
    let cancelled = false

    listJiraProjects(projectId)
      .then((list) => {
        if (cancelled) {
          return
        }

        if (isVisibleProjectList(list) && list.length > 0) {
          setProjects(list)
          setProjectsStatus('ready')
          setProjectsUnavailableReason(null)
        } else {
          setProjects([])
          setProjectsStatus('unavailable')
          setProjectsUnavailableReason('Enter a project key directly or paste a board link.')
        }
      })
      .catch((err: unknown) => {
        if (cancelled) {
          return
        }

        if (isReauthError(err)) {
          onReauthRequired()
        }

        setProjects([])
        setProjectsStatus('unavailable')

        if (err instanceof ApiError && err.status === 501) {
          setProjectsUnavailableReason('Project listing is unavailable on this connection. Enter a project key or paste a link.')
        } else {
          setProjectsUnavailableReason('Enter a project key directly or paste a board link.')
        }
      })

    getJiraBoardSource(projectId)
      .then((source) => {
        if (cancelled) {
          return
        }

        setSourceLoading(false)

        if (isValidBoardSource(source)) {
          setSavedSource(source)
          setView(source.view)
          setLinkInput(source.sourceUrl ?? '')
          setResolvedSourceUrl(source.sourceUrl ?? null)
          setEditing(false)
          void fetchPreview(null, 'preview')
        } else {
          setSavedSource(null)
          setEditing(true)
        }
      })
      .catch((err: unknown) => {
        if (cancelled) {
          return
        }

        if (isReauthError(err)) {
          onReauthRequired()
        }

        setSourceLoading(false)
        setSavedSource(null)
        setEditing(true)
        setFailure(apiErrorMessage(err, 'Could not read the saved board source.'))
      })

    return () => {
      cancelled = true
    }
  }, [projectId, fetchPreview, onReauthRequired])

  const projectKey = projectKeyDraft ?? savedSource?.projectKey ?? defaultProjectKey ?? ''
  const normalizedKey = projectKey.trim().toUpperCase()
  const showPicker = !sourceLoading && (editing || savedSource === null)

  const isIssueOnBoard = (issue: BoardSourceIssueSummary) =>
    issue.alreadyOnBoard || importedKeys.has(issue.key) || locallyImportedKeys.has(issue.key)

  const selectedKeys = (previewIssues ?? [])
    .filter((issue) => !isIssueOnBoard(issue) && selected.has(issue.key))
    .map((issue) => issue.key)

  const filterTerm = projectFilter.trim().toLowerCase()
  const filteredProjects = filterTerm
    ? projects.filter((p) => p.key.toLowerCase().includes(filterTerm) || p.name.toLowerCase().includes(filterTerm))
    : projects
  const hasSelectedInFiltered = normalizedKey.length > 0 && filteredProjects.some((p) => p.key.toUpperCase() === normalizedKey)
  const selectedProjectRecord = normalizedKey.length > 0 ? projects.find((p) => p.key.toUpperCase() === normalizedKey) : undefined

  const resolveLink = async (): Promise<string | null> => {
    const trimmed = linkInput.trim()

    if (trimmed.length === 0) {
      return null
    }

    const hostError = validateJiraLinkHost(trimmed, siteUrl)

    if (hostError) {
      setLinkError(hostError)
      setLinkNotice(null)
      return null
    }

    setBusy('resolve')
    setLinkError(null)
    setLinkNotice(null)
    setFailure(null)

    try {
      const resolved = await resolveJiraBoardSource(projectId, trimmed)

      if (!mountedRef.current) {
        return null
      }

      const key = resolved.projectKey.trim().toUpperCase()
      setProjectKeyDraft(key)
      setProjectFilter('')
      setResolvedSourceUrl(trimmed)
      setLinkNotice(`Resolved project ${key}.`)
      return key
    } catch (err) {
      if (!mountedRef.current) {
        return null
      }

      if (isReauthError(err)) {
        onReauthRequired()
      }

      setLinkError(apiErrorMessage(err, 'Could not resolve a Jira project from that link.'))
      return null
    } finally {
      if (mountedRef.current) {
        setBusy(null)
      }
    }
  }

  const handleLinkKeyDown = (e: KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Enter') {
      e.preventDefault()
      void resolveLink()
    }
  }

  const handleLoad = async (e: FormEvent) => {
    e.preventDefault()
    setFailure(null)
    setLinkError(null)

    let targetKey = normalizedKey
    let sourceUrlToSave = resolvedSourceUrl

    if (targetKey.length === 0 && linkInput.trim().length > 0) {
      const resolved = await resolveLink()

      if (!resolved) {
        return
      }

      targetKey = resolved
      sourceUrlToSave = linkInput.trim()
    }

    if (targetKey.length === 0) {
      setFailure('Choose a Jira project or paste a board link first.')
      return
    }

    setBusy('load')
    setImportResults(null)

    try {
      const saved = await saveJiraBoardSource(projectId, {
        projectKey: targetKey,
        view,
        sourceUrl: sourceUrlToSave,
      })

      if (!mountedRef.current) {
        return
      }

      setSavedSource(saved)
      setProjectKeyDraft(saved.projectKey)
      setView(saved.view)
      setResolvedSourceUrl(saved.sourceUrl)
      setEditing(false)
      await fetchPreview(null, 'load')
    } catch (err) {
      if (!mountedRef.current) {
        return
      }

      if (isReauthError(err)) {
        onReauthRequired()
      }

      setFailure(apiErrorMessage(err, 'Could not save the board source.'))
      setBusy(null)
    }
  }

  const handleSwitchSavedView = async (nextView: BoardSourceView) => {
    if (!savedSource || nextView === savedSource.view || busy !== null) {
      return
    }

    setView(nextView)
    setBusy('preview')
    setFailure(null)
    setImportResults(null)

    try {
      const saved = await saveJiraBoardSource(projectId, {
        projectKey: savedSource.projectKey,
        view: nextView,
        sourceUrl: savedSource.sourceUrl,
      })

      if (!mountedRef.current) {
        return
      }

      setSavedSource(saved)
      await fetchPreview(null, 'preview')
    } catch (err) {
      if (!mountedRef.current) {
        return
      }

      if (isReauthError(err)) {
        onReauthRequired()
      }

      setView(savedSource.view)
      setFailure(apiErrorMessage(err, 'Could not update the board view.'))
      setBusy(null)
    }
  }

  const openPicker = () => {
    if (savedSource) {
      setProjectKeyDraft(savedSource.projectKey)
      setView(savedSource.view)
      setLinkInput(savedSource.sourceUrl ?? '')
      setResolvedSourceUrl(savedSource.sourceUrl ?? null)
    }

    setLinkError(null)
    setLinkNotice(null)
    setFailure(null)
    setEditing(true)
  }

  const cancelPicker = () => {
    if (!savedSource) {
      return
    }

    setProjectKeyDraft(savedSource.projectKey)
    setView(savedSource.view)
    setLinkInput(savedSource.sourceUrl ?? '')
    setResolvedSourceUrl(savedSource.sourceUrl ?? null)
    setLinkError(null)
    setLinkNotice(null)
    setFailure(null)
    setEditing(false)
  }

  const toggleIssue = (key: string) => {
    setSelected((prev) => {
      const next = new Set(prev)

      if (next.has(key)) {
        next.delete(key)
      } else {
        next.add(key)
      }

      return next
    })
  }

  const handleImport = async () => {
    if (selectedKeys.length === 0) {
      return
    }

    setBusy('import')
    setFailure(null)

    try {
      const results = await importTickets(projectId, selectedKeys)

      if (!mountedRef.current) {
        return
      }

      setImportResults(results)
      const succeeded = results.filter((r) => r.outcome !== 'failed').map((r) => r.issueKey)

      if (succeeded.length > 0) {
        setLocallyImportedKeys((prev) => {
          const next = new Set(prev)

          for (const key of succeeded) {
            next.add(key)
          }

          return next
        })

        setSelected((prev) => {
          const next = new Set(prev)

          for (const key of succeeded) {
            next.delete(key)
          }

          return next
        })
      }
    } catch (err) {
      if (!mountedRef.current) {
        return
      }

      if (isReauthError(err)) {
        onReauthRequired()
      }

      setFailure(apiErrorMessage(err, 'Could not import the selected tickets.'))
    } finally {
      if (mountedRef.current) {
        setBusy(null)
      }
    }
  }

  return (
    <Card as="section" aria-label="Board source" padding="none">
      <CardHeader className="flex-wrap">
        <div className="flex flex-col gap-0.5">
          <h2
            ref={headingRef}
            tabIndex={-1}
            className="flex items-center gap-2 font-serif text-[18px] font-medium leading-snug text-foreground focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring"
          >
            <FolderKanban aria-hidden="true" className="size-4 shrink-0 text-primary" />
            <span>Board source</span>
          </h2>
          <p className="text-[13px] text-muted-foreground">Uses the project and sprint, not the board&apos;s saved filter.</p>
        </div>

        {!showPicker && savedSource && (
          <div className="flex flex-wrap items-center gap-2">
            <span className="inline-flex items-center rounded-pill border border-border bg-surface px-3 py-1 text-[13px] font-medium text-foreground">
              {`${savedSource.projectKey} · ${VIEW_LABEL[savedSource.view]}`}
            </span>
            <Button variant="secondary" disabled={busy !== null} onClick={() => void fetchPreview(null, 'preview')}>
              <RefreshCw aria-hidden="true" className={`size-4 ${busy === 'preview' ? 'animate-spin motion-reduce:animate-none' : ''}`} />
              <span>Refresh</span>
            </Button>
            <Button variant="ghost" disabled={busy !== null} onClick={openPicker}>
              <Pencil aria-hidden="true" className="size-4" />
              <span>Change</span>
            </Button>
          </div>
        )}
      </CardHeader>

      <div className="flex flex-col gap-4 p-4">
        {sourceLoading && (
          <p role="status" className="flex items-center gap-2 text-[14px] text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            <span>Loading board source…</span>
          </p>
        )}

        {showPicker && (
          <form onSubmit={(e) => void handleLoad(e)} aria-label="Board source picker" className="flex flex-col gap-4">
            <div className="grid gap-4 md:grid-cols-2">
              {projectsStatus === 'ready' ? (
                <div className="flex flex-col gap-2">
                  <Field label="Jira project">
                    <select
                      className={FIELD_INPUT_CLASS}
                      value={normalizedKey}
                      onChange={(e) => {
                        setProjectKeyDraft(e.target.value)
                        setResolvedSourceUrl(null)
                        setLinkNotice(null)
                      }}
                    >
                      <option value="">Choose a project…</option>
                      {normalizedKey.length > 0 && !hasSelectedInFiltered && (
                        <option value={normalizedKey}>
                          {selectedProjectRecord ? `${selectedProjectRecord.key} — ${selectedProjectRecord.name}` : normalizedKey}
                        </option>
                      )}
                      {filteredProjects.map((p) => (
                        <option key={p.key} value={p.key}>
                          {p.key} — {p.name}
                        </option>
                      ))}
                    </select>
                  </Field>
                  <div>
                    <label htmlFor={projectFilterId} className="sr-only">
                      Filter Jira projects
                    </label>
                    <input
                      id={projectFilterId}
                      type="search"
                      className={FIELD_INPUT_CLASS}
                      placeholder="Filter projects by key or name…"
                      value={projectFilter}
                      onChange={(e) => setProjectFilter(e.target.value)}
                    />
                  </div>
                </div>
              ) : (
                <Field
                  label="Jira project key"
                  hint={projectsStatus === 'loading' ? 'Loading visible Jira projects…' : (projectsUnavailableReason ?? undefined)}
                >
                  <input
                    className={`${FIELD_INPUT_CLASS} font-mono uppercase`}
                    placeholder="ABC"
                    value={projectKey}
                    onChange={(e) => {
                      setProjectKeyDraft(e.target.value)
                      setResolvedSourceUrl(null)
                      setLinkNotice(null)
                    }}
                  />
                </Field>
              )}

              <div className="flex flex-col gap-2">
                <Field label="Paste a board or issue link" error={linkError}>
                  {(controlProps) => (
                    <div className="flex flex-wrap items-center gap-2">
                      <input
                        {...controlProps}
                        type="text"
                        inputMode="url"
                        className={`${FIELD_INPUT_CLASS} min-w-0 flex-1`}
                        placeholder={GENERIC_LINK_PLACEHOLDER}
                        value={linkInput}
                        onChange={(e) => {
                          setLinkInput(e.target.value)
                          setLinkError(null)
                          setLinkNotice(null)
                        }}
                        onKeyDown={handleLinkKeyDown}
                      />
                      <Button variant="secondary" disabled={busy !== null || linkInput.trim().length === 0} onClick={() => void resolveLink()}>
                        {busy === 'resolve' ? (
                          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                        ) : (
                          <Link2 aria-hidden="true" className="size-4" />
                        )}
                        <span>Resolve link</span>
                      </Button>
                    </div>
                  )}
                </Field>
                {linkNotice && (
                  <p role="status" className="flex items-center gap-1.5 text-[13px] text-success">
                    <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
                    <span>{linkNotice}</span>
                  </p>
                )}
              </div>
            </div>

            <div className="flex flex-wrap items-center justify-between gap-3">
              <BoardViewSegmentedControl value={view} disabled={busy !== null} onChange={setView} />

              <div className="flex items-center gap-2">
                {savedSource && (
                  <Button variant="ghost" disabled={busy !== null} onClick={cancelPicker}>
                    Cancel
                  </Button>
                )}
                <Button variant="primary" type="submit" disabled={busy !== null || (normalizedKey.length === 0 && linkInput.trim().length === 0)}>
                  {busy === 'load' && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
                  <span>Load</span>
                </Button>
              </div>
            </div>
          </form>
        )}

        {!showPicker && savedSource && (
          <div className="flex flex-wrap items-center justify-between gap-2">
            <BoardViewSegmentedControl
              value={savedSource.view}
              disabled={busy !== null}
              onChange={(nextView) => void handleSwitchSavedView(nextView)}
            />
          </div>
        )}

        {failure && (
          <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="size-4 shrink-0" />
            <span>{failure}</span>
          </p>
        )}

        {importResults && <ImportSummary results={importResults} onOpenTicket={onOpenTicket} />}

        {!showPicker && busy === 'preview' && previewIssues === null && (
          <p role="status" className="flex items-center gap-2 text-[14px] text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            <span>Loading tickets…</span>
          </p>
        )}

        {previewIssues && previewIssues.length === 0 && (
          <p className="text-[14px] text-muted-foreground">
            No matching tickets found in {VIEW_LABEL[savedSource?.view ?? view].toLowerCase()}.
          </p>
        )}

        {previewIssues && previewIssues.length > 0 && (
          <div className="flex flex-col gap-3">
            <ul aria-label="Board source preview" className="flex flex-col divide-y divide-border rounded-card border border-border bg-surface">
              {previewIssues.map((issue) => {
                const onBoard = isIssueOnBoard(issue)
                const checked = !onBoard && selected.has(issue.key)

                return (
                  <li key={issue.key}>
                    <label
                      className={`flex items-start gap-3 px-3 py-2.5 transition-colors duration-150 ease-out ${
                        onBoard ? 'cursor-default opacity-80' : 'cursor-pointer hover:bg-muted/60'
                      }`}
                    >
                      <input
                        type="checkbox"
                        className="mt-1 size-4 shrink-0"
                        aria-label={`Select ${issue.key}`}
                        checked={checked}
                        disabled={onBoard}
                        onChange={() => toggleIssue(issue.key)}
                      />
                      <span className="flex min-w-0 flex-1 flex-col gap-1">
                        <span className="flex flex-wrap items-center gap-2 text-[13px] text-muted-foreground">
                          <span className="font-mono text-[12.5px] font-medium text-foreground">{issue.key}</span>
                          {issue.issueType && <span>{issue.issueType}</span>}
                          {issue.status && (
                            <span className="rounded-pill border border-border bg-card px-2 py-0.5 text-[12px] text-foreground">
                              {issue.status}
                            </span>
                          )}
                          {issue.priority && <span>{issue.priority}</span>}
                          {onBoard && (
                            <Chip tone="success" icon={CheckCircle2}>
                              On board
                            </Chip>
                          )}
                        </span>
                        <span className="break-words text-[14px] text-foreground">{issue.summary}</span>
                      </span>
                    </label>
                  </li>
                )
              })}
            </ul>

            <div className="flex flex-wrap items-center gap-2">
              <Button variant="primary" disabled={busy !== null || selectedKeys.length === 0} onClick={() => void handleImport()}>
                {busy === 'import' ? (
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                ) : (
                  <Download aria-hidden="true" className="size-4" />
                )}
                <span>{selectedKeys.length === 1 ? 'Import 1 ticket' : `Import ${selectedKeys.length} tickets`}</span>
              </Button>
              {!isLast && nextPageToken && (
                <Button variant="secondary" disabled={busy !== null} onClick={() => void fetchPreview(nextPageToken, 'more')}>
                  {busy === 'more' && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
                  <span>Load more</span>
                </Button>
              )}
              <span className="ml-auto text-[13px] text-muted-foreground">{previewIssues.length} shown</span>
            </div>
          </div>
        )}
      </div>
    </Card>
  )
}
