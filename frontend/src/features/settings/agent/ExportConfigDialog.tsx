import { useEffect, useId, useMemo, useRef, useState } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronUp,
  FileOutput,
  FilePlus2,
  GitBranch,
  Loader2,
  RefreshCw,
  X,
  XCircle,
} from 'lucide-react'
import { Button, Chip } from '../../../components'
import { ApiError, apiErrorMessage } from '../../../lib/api'
import { exportAgentConfig, type ExportAgentConfigResponse, type ExportFileDiff } from './automationApi'
import { ManifestDiffView } from './manifestDiff'

export interface ExportConfigDialogProps {
  open: boolean
  projectId: string
  projectName: string
  onClose: () => void
  onExported?: () => void
}

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

interface PreviewState {
  key: string
  data: ExportAgentConfigResponse | null
  error: string | null
}

function fileStatusChip(file: ExportFileDiff) {
  if (file.status === 'create') {
    return { label: 'Create', tone: 'success' as const, icon: FilePlus2 }
  }

  if (file.status === 'changed') {
    return { label: 'Changed', tone: 'warning' as const, icon: AlertTriangle }
  }

  return { label: 'Unchanged', tone: 'neutral' as const, icon: CheckCircle2 }
}

/**
 * Accessible Warm Paper modal dialog for exporting trusted project AI agent configuration
 * to `<repoRoot>/.kanbanshift/` files. Always previews via `dryRun: true` first, requires
 * explicit overwrite confirmation on conflicts, and never commits to Git (D26).
 */
export function ExportConfigDialog({ open, projectId, projectName, onClose, onExported }: ExportConfigDialogProps) {
  if (!open) {
    return null
  }

  return (
    <ExportConfigDialogBody
      key={projectId}
      projectId={projectId}
      projectName={projectName}
      onClose={onClose}
      onExported={onExported}
    />
  )
}

function ExportConfigDialogBody({
  projectId,
  projectName,
  onClose,
  onExported,
}: Omit<ExportConfigDialogProps, 'open'>) {
  const baseId = useId()
  const dialogRef = useRef<HTMLElement>(null)
  const closeRef = useRef<HTMLButtonElement>(null)
  const onCloseRef = useRef(onClose)
  const writingRef = useRef(false)

  const [retryCount, setRetryCount] = useState(0)
  const [previewState, setPreviewState] = useState<PreviewState>({ key: '', data: null, error: null })
  const [expandedOverrides, setExpandedOverrides] = useState<Record<string, boolean>>({})
  const [confirmOverwrite, setConfirmOverwrite] = useState(false)
  const [writing, setWriting] = useState(false)
  const [writeError, setWriteError] = useState<string | null>(null)
  const [writtenFiles, setWrittenFiles] = useState<string[] | null>(null)

  useEffect(() => {
    onCloseRef.current = onClose
  }, [onClose])

  useEffect(() => {
    writingRef.current = writing
  }, [writing])

  useEffect(() => {
    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    closeRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        if (!writingRef.current) {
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

  const requestKey = `${projectId}:${retryCount}`
  const loading = previewState.key !== requestKey
  const preview = previewState.key === requestKey ? previewState.data : null
  const loadError = previewState.key === requestKey ? previewState.error : null

  useEffect(() => {
    const controller = new AbortController()
    let active = true

    exportAgentConfig(projectId, { dryRun: true, overwrite: false }, controller.signal)
      .then((res) => {
        if (!active || controller.signal.aborted) {
          return
        }

        setPreviewState({ key: requestKey, data: res, error: null })
      })
      .catch((err: unknown) => {
        if (!active || controller.signal.aborted) {
          return
        }

        if (err instanceof DOMException && err.name === 'AbortError') {
          return
        }

        setPreviewState({
          key: requestKey,
          data: null,
          error: apiErrorMessage(err, 'Could not preview repository export.'),
        })
      })

    return () => {
      active = false
      controller.abort()
    }
  }, [projectId, requestKey])

  const counts = useMemo(() => {
    const files = preview?.files ?? []
    let created = 0
    let changed = 0
    let unchanged = 0

    for (const file of files) {
      if (file.status === 'create') {
        created += 1
      } else if (file.status === 'changed') {
        changed += 1
      } else {
        unchanged += 1
      }
    }

    return { created, changed, unchanged, writable: created + changed }
  }, [preview])

  const conflicts = preview?.conflicts ?? []
  const hasConflicts = conflicts.length > 0
  const nothingToWrite = !loading && preview !== null && counts.writable === 0
  const canWrite =
    !loading &&
    !writing &&
    loadError === null &&
    preview !== null &&
    counts.writable > 0 &&
    (!hasConflicts || confirmOverwrite) &&
    writtenFiles === null

  const isFileExpanded = (file: ExportFileDiff): boolean => {
    if (file.path in expandedOverrides) {
      return Boolean(expandedOverrides[file.path])
    }

    return file.status !== 'unchanged'
  }

  const toggleFile = (file: ExportFileDiff) => {
    const current = isFileExpanded(file)
    setExpandedOverrides((prev) => ({ ...prev, [file.path]: !current }))
  }

  const handleWrite = async () => {
    if (!canWrite) {
      return
    }

    setWriting(true)
    setWriteError(null)

    try {
      const res = await exportAgentConfig(projectId, {
        dryRun: false,
        overwrite: hasConflicts,
      })
      setWrittenFiles(res.written)
      setPreviewState({ key: requestKey, data: res, error: null })

      if (onExported) {
        onExported()
      }
    } catch (err) {
      if (err instanceof ApiError && (err.status === 409 || err.code === 'conflicts')) {
        setWriteError(
          err.message ||
            'One or more repository manifest files changed on disk. Review the updated diff and confirm overwrite to continue.',
        )
        setConfirmOverwrite(false)
        setRetryCount((v) => v + 1)
      } else {
        setWriteError(apiErrorMessage(err, 'Could not write repository manifest files.'))
      }
    } finally {
      setWriting(false)
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={`${baseId}-title`}
        aria-describedby={`${baseId}-body`}
        className="flex max-h-[85vh] w-full max-w-3xl flex-col gap-4 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start justify-between gap-3">
          <div className="flex items-start gap-2.5">
            <FileOutput aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
            <div className="flex flex-col gap-0.5">
              <h2 id={`${baseId}-title`} className="font-serif text-[20px] font-medium leading-snug text-foreground">
                Export to repository
              </h2>
              <p id={`${baseId}-body`} className="text-[13px] text-muted-foreground">
                Export trusted AI agent configuration for {projectName} to <code className="font-mono text-[12.5px]">.kanbanshift/</code>.
              </p>
            </div>
          </div>

          <Button
            ref={closeRef}
            variant="icon"
            aria-label="Close export dialog"
            title="Close"
            disabled={writing}
            onClick={onClose}
          >
            <X aria-hidden="true" className="size-4" />
          </Button>
        </div>

        <p className="flex items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[13px] text-muted-foreground">
          <GitBranch aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <span>Files are written to your repository root without committing to Git.</span>
        </p>

        <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto pr-0.5">
          {loading && (
            <p className="flex items-center gap-2 py-4 text-[13px] text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              <span>Previewing repository manifest files…</span>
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
                Retry preview
              </Button>
            </div>
          )}

          {writtenFiles !== null && (
            <div role="status" className="flex flex-col gap-2 rounded-card border border-success/40 bg-surface p-3.5 text-[13px]">
              <p className="flex items-center gap-1.5 font-semibold text-foreground">
                <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
                <span>
                  Wrote {writtenFiles.length} {writtenFiles.length === 1 ? 'file' : 'files'} to the repository without committing to Git.
                </span>
              </p>
              {writtenFiles.length > 0 && (
                <ul aria-label="Written files" className="ml-5 list-disc font-mono text-[12.5px] text-foreground">
                  {writtenFiles.map((filePath) => (
                    <li key={filePath}>{filePath}</li>
                  ))}
                </ul>
              )}
            </div>
          )}

          {!loading && preview && preview.files.length === 0 && writtenFiles === null && (
            <p className="rounded-card border border-border bg-surface p-4 text-[14px] text-muted-foreground">
              No trusted project skills, hooks, MCP tools, verification commands, or custom permission rules are configured to export yet.
            </p>
          )}

          {!loading && preview && preview.files.length > 0 && (
            <>
              <div className="flex flex-wrap items-center gap-2 text-[13px] text-muted-foreground">
                <span>
                  {preview.files.length} {preview.files.length === 1 ? 'file' : 'files'} inspected:
                </span>
                {counts.created > 0 && (
                  <Chip tone="success" icon={FilePlus2}>
                    {counts.created} to create
                  </Chip>
                )}
                {counts.changed > 0 && (
                  <Chip tone="warning" icon={AlertTriangle}>
                    {counts.changed} changed
                  </Chip>
                )}
                {counts.unchanged > 0 && (
                  <Chip tone="neutral" icon={CheckCircle2}>
                    {counts.unchanged} unchanged
                  </Chip>
                )}
              </div>

              {nothingToWrite && writtenFiles === null && (
                <p className="rounded-card border border-border bg-surface p-3 text-[13px] text-muted-foreground">
                  All repository manifest files already match your trusted configuration. Nothing needs to be written.
                </p>
              )}

              <div className="flex flex-col gap-2.5">
                {preview.files.map((file, index) => {
                  const badge = fileStatusChip(file)
                  const expanded = isFileExpanded(file)
                  const panelId = `${baseId}-file-${index}`

                  return (
                    <article
                      key={file.path}
                      aria-label={file.path}
                      className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3"
                    >
                      <div className="flex flex-wrap items-center justify-between gap-2">
                        <div className="flex min-w-0 flex-wrap items-center gap-2">
                          <span className="truncate font-mono text-[12.5px] font-medium text-foreground" title={file.path}>
                            {file.path}
                          </span>
                          <Chip tone={badge.tone} icon={badge.icon}>
                            {badge.label}
                          </Chip>
                        </div>

                        <Button
                          variant="ghost"
                          aria-expanded={expanded}
                          aria-controls={panelId}
                          onClick={() => toggleFile(file)}
                        >
                          {expanded ? (
                            <ChevronUp aria-hidden="true" className="size-4" />
                          ) : (
                            <ChevronDown aria-hidden="true" className="size-4" />
                          )}
                          {expanded ? 'Hide preview' : 'Show preview'}
                        </Button>
                      </div>

                      {expanded && (
                        <div id={panelId} className="flex flex-col gap-2">
                          {file.status === 'changed' && file.currentContent !== null && (
                            <ManifestDiffView
                              currentText={file.currentContent}
                              proposedText={file.proposedContent}
                              label={`Diff for ${file.path}`}
                            />
                          )}

                          {file.status === 'changed' && file.currentContent === null && (
                            <>
                              <p className="text-[13px] text-muted-foreground">
                                Existing file could not be shown as UTF-8 text. Overwriting will replace it with:
                              </p>
                              <pre
                                aria-label={`Proposed content for ${file.path}`}
                                className="max-h-60 overflow-auto whitespace-pre-wrap break-words rounded-input border border-border bg-card p-3 font-mono text-[12.5px] text-foreground"
                              >
                                {file.proposedContent}
                              </pre>
                            </>
                          )}

                          {file.status === 'create' && (
                            <ManifestDiffView
                              currentText={null}
                              proposedText={file.proposedContent}
                              label={`Diff for ${file.path}`}
                            />
                          )}

                          {file.status === 'unchanged' && (
                            <pre
                              aria-label={`Content of ${file.path}`}
                              className="max-h-60 overflow-auto whitespace-pre-wrap break-words rounded-input border border-border bg-card p-3 font-mono text-[12.5px] text-foreground"
                            >
                              {file.proposedContent}
                            </pre>
                          )}
                        </div>
                      )}
                    </article>
                  )
                })}
              </div>
            </>
          )}

          {hasConflicts && writtenFiles === null && (
            <label className="flex items-start gap-2.5 rounded-card border border-warning/40 bg-surface p-3 text-[13px] text-foreground">
              <input
                type="checkbox"
                checked={confirmOverwrite}
                disabled={writing}
                onChange={(e) => setConfirmOverwrite(e.target.checked)}
                className="mt-0.5"
              />
              <span>
                Overwrite {conflicts.length} changed {conflicts.length === 1 ? 'file' : 'files'}
              </span>
            </label>
          )}

          {writeError && (
            <p role="alert" className="flex items-start gap-1.5 text-[13px] text-danger">
              <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
              <span>{writeError}</span>
            </p>
          )}
        </div>

        <div className="flex flex-wrap items-center justify-end gap-2 border-t border-border pt-3">
          <Button variant="secondary" disabled={writing} onClick={onClose}>
            {writtenFiles !== null ? 'Done' : 'Cancel'}
          </Button>
          <Button variant="primary" disabled={!canWrite} onClick={() => void handleWrite()}>
            <FileOutput aria-hidden="true" className="size-4" />
            {writing ? 'Writing files…' : 'Write files'}
          </Button>
        </div>
      </section>
    </div>
  )
}
