import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { AlertTriangle, Copy, FolderGit2, Loader2, RefreshCw, X, XCircle } from 'lucide-react'
import { Button } from '../../../components'
import { formatProviderScope, formatRuleKindLabel, formatStepScope } from '../../../lib/agentLabels'
import { apiErrorMessage } from '../../../lib/api'
import {
  copyAgentRule,
  fetchGlobalAgentConfig,
  type CopyRuleResponse,
  type GlobalProjectOption,
} from './automationApi'

export interface CopyRuleDialogProps {
  open: boolean
  ruleId: string
  ruleName: string
  ruleKind: 'skill' | 'hook'
  ruleSteps?: readonly string[] | string
  ruleProviders?: readonly string[] | string
  projects?: readonly GlobalProjectOption[]
  excludeProjectId?: string
  onClose: () => void
  onCopied: (result: CopyRuleResponse, targetProjectNames: string[]) => void
}

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

interface ProjectsFetchState {
  key: string
  projects: GlobalProjectOption[] | null
  error: string | null
}

/**
 * Accessible Warm Paper modal dialog for copying a skill or hook to one or more target projects.
 * Copied items always start disabled and untrusted in every target project (D25).
 */
export function CopyRuleDialog({
  open,
  ruleId,
  ruleName,
  ruleKind,
  ruleSteps,
  ruleProviders,
  projects,
  excludeProjectId,
  onClose,
  onCopied,
}: CopyRuleDialogProps) {
  if (!open) {
    return null
  }

  return (
    <CopyRuleDialogBody
      key={`${ruleId}-${excludeProjectId ?? 'all'}`}
      ruleId={ruleId}
      ruleName={ruleName}
      ruleKind={ruleKind}
      ruleSteps={ruleSteps}
      ruleProviders={ruleProviders}
      projects={projects}
      excludeProjectId={excludeProjectId}
      onClose={onClose}
      onCopied={onCopied}
    />
  )
}

function CopyRuleDialogBody({
  ruleId,
  ruleName,
  ruleKind,
  ruleSteps,
  ruleProviders,
  projects,
  excludeProjectId,
  onClose,
  onCopied,
}: Omit<CopyRuleDialogProps, 'open'>) {
  const baseId = useId()
  const dialogRef = useRef<HTMLElement>(null)
  const closeRef = useRef<HTMLButtonElement>(null)
  const onCloseRef = useRef(onClose)
  const submittingRef = useRef(false)

  const [retryCount, setRetryCount] = useState(0)
  const [fetchState, setFetchState] = useState<ProjectsFetchState>({ key: '', projects: null, error: null })
  const [selectedIds, setSelectedIds] = useState<string[]>([])
  const [submitting, setSubmitting] = useState(false)
  const [submitError, setSubmitError] = useState<string | null>(null)

  useEffect(() => {
    onCloseRef.current = onClose
  }, [onClose])

  useEffect(() => {
    submittingRef.current = submitting
  }, [submitting])

  useEffect(() => {
    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    closeRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        if (!submittingRef.current) {
          e.preventDefault()
          onCloseRef.current()
        }

        return
      }

      if (e.key !== 'Tab') {
        return
      }

      const container = dialogRef.current

      if (!container) {
        return
      }

      const focusable = Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR))

      if (focusable.length === 0) {
        e.preventDefault()
        container.focus()
        return
      }

      const first = focusable[0]!
      const last = focusable[focusable.length - 1]!
      const active = document.activeElement instanceof HTMLElement ? document.activeElement : null
      const inside = active !== null && container.contains(active)

      if (e.shiftKey) {
        if (!inside || active === first) {
          e.preventDefault()
          last.focus()
        }
      } else if (!inside || active === last) {
        e.preventDefault()
        first.focus()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previousFocus && previousFocus.isConnected) {
        previousFocus.focus()
      }
    }
  }, [])

  const needsFetch = projects === undefined
  const requestKey = `${ruleId}:${retryCount}`
  const loading = needsFetch && fetchState.key !== requestKey
  const loadError = needsFetch && fetchState.key === requestKey ? fetchState.error : null

  useEffect(() => {
    if (!needsFetch) {
      return undefined
    }

    const controller = new AbortController()
    let active = true

    fetchGlobalAgentConfig(controller.signal)
      .then((res) => {
        if (!active || controller.signal.aborted) {
          return
        }

        setFetchState({ key: requestKey, projects: res.projects, error: null })
      })
      .catch((err: unknown) => {
        if (!active || controller.signal.aborted) {
          return
        }

        if (err instanceof DOMException && err.name === 'AbortError') {
          return
        }

        setFetchState({
          key: requestKey,
          projects: null,
          error: apiErrorMessage(err, 'Could not load projects.'),
        })
      })

    return () => {
      active = false
      controller.abort()
    }
  }, [needsFetch, requestKey])

  const availableProjects = useMemo(() => {
    const source = projects !== undefined ? projects : (fetchState.key === requestKey ? fetchState.projects : null) ?? []

    if (!excludeProjectId) {
      return [...source]
    }

    return source.filter((project) => project.id !== excludeProjectId)
  }, [projects, fetchState, requestKey, excludeProjectId])

  const selectedSet = useMemo(() => new Set(selectedIds), [selectedIds])

  const toggleProject = (projectId: string) => {
    setSelectedIds((prev) => {
      if (prev.includes(projectId)) {
        return prev.filter((id) => id !== projectId)
      }

      return [...prev, projectId]
    })
  }

  const handleCopy = async () => {
    if (loading || submitting || selectedIds.length === 0) {
      return
    }

    setSubmitting(true)
    setSubmitError(null)

    try {
      const targetNames = availableProjects.filter((p) => selectedSet.has(p.id)).map((p) => p.name)
      const result = await copyAgentRule(ruleId, selectedIds)
      onCopied(result, targetNames)
      onClose()
    } catch (err) {
      setSubmitError(apiErrorMessage(err, 'Could not copy rule to the selected projects.'))
    } finally {
      setSubmitting(false)
    }
  }

  const canSubmit = !loading && !submitting && loadError === null && selectedIds.length > 0

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={`${baseId}-title`}
        aria-describedby={`${baseId}-body`}
        className="flex max-h-[85vh] w-full max-w-lg flex-col gap-4 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-start gap-2.5">
            <Copy aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
            <div className="flex flex-col gap-0.5">
              <h2 id={`${baseId}-title`} className="font-serif text-[20px] font-medium leading-snug text-foreground">
                Copy to projects
              </h2>
              <p id={`${baseId}-body`} className="text-[13px] text-muted-foreground">
                Copy {formatRuleKindLabel(ruleKind)} <span className="font-mono text-[12.5px] text-foreground">{ruleName}</span> into selected projects.
              </p>
              {ruleSteps !== undefined && (
                <p className="text-[12px] text-muted-foreground">
                  {ruleKind === 'skill'
                    ? `Step: ${formatStepScope(ruleSteps)} · Provider: ${formatProviderScope(ruleProviders)}`
                    : `Step: ${formatStepScope(ruleSteps)}`}
                </p>
              )}
            </div>
          </div>

          <Button
            ref={closeRef}
            variant="icon"
            aria-label="Close copy dialog"
            title="Close"
            disabled={submitting}
            onClick={onClose}
          >
            <X aria-hidden="true" className="size-4" />
          </Button>
        </div>

        <p className="flex items-start gap-2 rounded-card border border-warning/40 bg-surface px-3 py-2.5 text-[13px] text-foreground">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          <span>Copied items start disabled and untrusted in target projects.</span>
        </p>

        <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto pr-0.5">
          {loading && (
            <p className="flex items-center gap-2 py-3 text-[13px] text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              <span>Loading projects…</span>
            </p>
          )}

          {loadError && (
            <div className="flex flex-col items-start gap-2">
              <p role="alert" className="flex items-start gap-1.5 text-[13px] text-danger">
                <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                <span>{loadError}</span>
              </p>
              <Button variant="secondary" onClick={() => setRetryCount((v) => v + 1)}>
                <RefreshCw aria-hidden="true" className="size-4" />
                Retry
              </Button>
            </div>
          )}

          {!loading && !loadError && availableProjects.length === 0 && (
            <p className="rounded-card border border-border bg-surface p-3.5 text-[13px] text-muted-foreground">
              {excludeProjectId
                ? 'No other projects available to copy to. Add another project in Settings -> General first.'
                : 'No projects configured yet. Add a project in Settings -> General first.'}
            </p>
          )}

          {!loading && !loadError && availableProjects.length > 0 && (
            <fieldset disabled={submitting} className="flex flex-col gap-2">
              <legend className="mb-1.5 text-[13px] font-semibold text-muted-foreground">Target projects</legend>
              <div className="flex flex-col gap-2">
                {availableProjects.map((project) => {
                  const checked = selectedSet.has(project.id)

                  return (
                    <label
                      key={project.id}
                      className={`flex cursor-pointer items-center gap-2.5 rounded-card border px-3 py-2.5 text-[14px] transition-colors duration-150 ease-out ${
                        checked ? 'border-primary bg-card text-foreground' : 'border-border bg-surface text-foreground hover:bg-muted/60'
                      }`}
                    >
                      <input
                        type="checkbox"
                        checked={checked}
                        disabled={submitting}
                        onChange={() => toggleProject(project.id)}
                      />
                      <FolderGit2 aria-hidden="true" className={`size-4 shrink-0 ${checked ? 'text-primary' : 'text-muted-foreground'}`} />
                      <span className="truncate font-medium">{project.name}</span>
                    </label>
                  )
                })}
              </div>
            </fieldset>
          )}

          {submitError && (
            <p role="alert" className="flex items-start gap-1.5 text-[13px] text-danger">
              <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
              <span>{submitError}</span>
            </p>
          )}
        </div>

        <div className="flex flex-wrap items-center justify-end gap-2 border-t border-border pt-3">
          <Button variant="secondary" disabled={submitting} onClick={onClose}>
            Cancel
          </Button>
          <Button variant="primary" disabled={!canSubmit} onClick={() => void handleCopy()}>
            <Copy aria-hidden="true" className="size-4" />
            {submitting ? 'Copying…' : 'Copy'}
          </Button>
        </div>
      </section>
    </div>
  )
}
