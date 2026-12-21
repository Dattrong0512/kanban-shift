import { useCallback, useEffect, useRef, useState } from 'react'
import { Loader2, SlidersHorizontal, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { apiErrorMessage } from '../../lib/api'
import { formatShortModel } from '../agents/agentApi'
import { patchWorkflowCardModels } from '../board/useWorkflowCards'
import { ModelEffortPicker, type ModelChoice } from '../providers/ModelEffortPicker'
import {
  listAdditionalProviders,
  listProviders,
  type ProviderKind,
  type ProviderModel,
} from '../providers/providerApi'
import { updateTicketModels, type WorkflowCard } from './workflowApi'

interface ProviderModelsEntry {
  displayName: string
  models: ProviderModel[]
}

const PROVIDER_NAME: Record<ProviderKind, string> = {
  claudeCode: 'Claude Code',
  codex: 'Codex',
  geminiCli: 'Gemini CLI',
}

function modelButtonLabel(workflow: WorkflowCard | null): { text: string; isCustom: boolean } {
  if (!workflow) {
    return { text: 'Model · Default', isCustom: false }
  }

  const hasCustom = Boolean(
    workflow.codeModel || workflow.codeEffort || workflow.reviewModel || workflow.reviewEffort,
  )

  if (!hasCustom) {
    return { text: 'Model · Default', isCustom: false }
  }

  const shortCode = formatShortModel(workflow.codeModel)
  return { text: shortCode ? `Model · ${shortCode}` : 'Model · Custom', isCustom: true }
}

export interface TicketModelControlProps {
  projectId: string | null
  ticketId: string
  workflow: WorkflowCard | null
}

/**
 * Compact per-ticket coding/review model & reasoning control shown next to Filter when a ticket is selected.
 * Saves/resets via PUT /api/tickets/{ticketId}/workflow/models and applies to future structured steps only.
 */
export function TicketModelControl({ projectId, ticketId, workflow }: TicketModelControlProps) {
  const [open, setOpen] = useState(false)
  const [providerMap, setProviderMap] = useState<Map<ProviderKind, ProviderModelsEntry>>(() => new Map())
  const [loadingProviders, setLoadingProviders] = useState(false)
  const [codeChoice, setCodeChoice] = useState<ModelChoice>({ model: '', effort: '' })
  const [reviewChoice, setReviewChoice] = useState<ModelChoice>({ model: '', effort: '' })
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [prevTicketId, setPrevTicketId] = useState(ticketId)

  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  if (ticketId !== prevTicketId) {
    setPrevTicketId(ticketId)
    setOpen(false)
    setError(null)
  }

  const codeProvider = workflow?.codeProvider ?? null
  const reviewProvider = workflow?.reviewProvider ?? codeProvider

  const loadProviderModels = useCallback(() => {
    setLoadingProviders(true)
    Promise.all([listProviders().catch(() => []), listAdditionalProviders().catch(() => [])])
      .then(([primary, additional]) => {
        const next = new Map<ProviderKind, ProviderModelsEntry>()

        for (const p of Array.isArray(primary) ? primary : []) {
          next.set(p.kind, {
            displayName: p.displayName,
            models: Array.isArray(p.models) ? p.models : [],
          })
        }

        for (const a of Array.isArray(additional) ? additional : []) {
          next.set(a.kind, {
            displayName: a.name,
            models: Array.isArray(a.models) ? a.models : [],
          })
        }

        setProviderMap(next)
      })
      .finally(() => {
        setLoadingProviders(false)
      })
  }, [])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (e: MouseEvent) => {
      if (!containerRef.current?.contains(e.target as Node)) {
        setOpen(false)
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    return () => window.removeEventListener('mousedown', onMouseDown)
  }, [open])

  const openPopover = () => {
    if (open) {
      setOpen(false)
      return
    }

    setCodeChoice({
      model: workflow?.codeModel ?? '',
      effort: workflow?.codeEffort ?? '',
    })
    setReviewChoice({
      model: workflow?.reviewModel ?? '',
      effort: workflow?.reviewEffort ?? '',
    })
    setError(null)
    setOpen(true)

    if (codeProvider) {
      loadProviderModels()
    }
  }

  const closePopover = () => {
    setOpen(false)
    triggerRef.current?.focus()
  }

  const persist = async (body: {
    codeModel: string | null
    codeEffort: string | null
    reviewModel: string | null
    reviewEffort: string | null
  }) => {
    setSaving(true)
    setError(null)

    try {
      const updated = await updateTicketModels(ticketId, body)
      patchWorkflowCardModels(projectId, updated)
      closePopover()
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not update ticket model settings.'))
    } finally {
      setSaving(false)
    }
  }

  const label = modelButtonLabel(workflow)
  const codeEntry = codeProvider ? providerMap.get(codeProvider) : undefined
  const reviewEntry = reviewProvider ? providerMap.get(reviewProvider) : undefined

  return (
    <div ref={containerRef} className="relative shrink-0">
      <Button
        ref={triggerRef}
        variant="secondary"
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-label={label.text}
        title={label.isCustom ? 'Custom model settings for this ticket' : 'Using default provider model'}
        onClick={openPopover}
        className={`h-8 max-w-52 px-3 text-[13px] ${label.isCustom ? 'border-primary/70 text-foreground' : 'text-muted-foreground'}`}
      >
        <SlidersHorizontal aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="truncate">{label.text}</span>
      </Button>

      {open && (
        <div
          role="dialog"
          aria-label="Ticket model settings"
          onKeyDown={(e) => {
            if (e.key === 'Escape') {
              e.preventDefault()
              closePopover()
            }
          }}
          className="absolute left-0 z-30 mt-1.5 flex w-[min(92vw,420px)] flex-col gap-3 rounded-card border border-border bg-card p-3.5 text-[13px] shadow-card-drag"
        >
          {!codeProvider ? (
            <p className="text-[12.5px] text-muted-foreground">
              Set up this ticket first to pick its provider and customize models.
            </p>
          ) : (
            <>
              <div className="flex flex-col gap-2">
                <div className="flex items-center justify-between gap-2">
                  <span className="text-[13px] font-semibold text-foreground">Code agent</span>
                  <span className="text-[12px] text-muted-foreground">
                    {codeEntry?.displayName ?? PROVIDER_NAME[codeProvider]}
                  </span>
                </div>
                {loadingProviders && providerMap.size === 0 ? (
                  <p className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
                    <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                    <span>Loading models…</span>
                  </p>
                ) : (
                  <div className="flex flex-wrap items-center gap-2">
                    <ModelEffortPicker
                      idPrefix={`toolbar-${ticketId}-code`}
                      providerKind={codeProvider}
                      models={codeEntry?.models ?? []}
                      value={codeChoice}
                      disabled={saving}
                      onChange={setCodeChoice}
                    />
                  </div>
                )}
              </div>

              {reviewProvider && (
                <div className="flex flex-col gap-2 border-t border-border pt-2.5">
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-[13px] font-semibold text-foreground">Review agent</span>
                    <span className="text-[12px] text-muted-foreground">
                      {reviewEntry?.displayName ?? PROVIDER_NAME[reviewProvider]}
                      {workflow?.reviewProvider ? '' : ' (same as code)'}
                    </span>
                  </div>
                  <div className="flex flex-wrap items-center gap-2">
                    <ModelEffortPicker
                      idPrefix={`toolbar-${ticketId}-review`}
                      providerKind={reviewProvider}
                      models={reviewEntry?.models ?? []}
                      value={reviewChoice}
                      disabled={saving}
                      onChange={setReviewChoice}
                    />
                  </div>
                </div>
              )}

              <p className="text-[12px] text-muted-foreground">
                Applies to the next structured step only. Does not restart open terminals or change approvals.
              </p>

              {error && (
                <p role="alert" className="flex items-center gap-1.5 text-[12px] text-danger">
                  <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>{error}</span>
                </p>
              )}

              <div className="flex flex-wrap items-center justify-end gap-2 border-t border-border pt-2.5">
                <Button
                  variant="ghost"
                  disabled={saving || (!label.isCustom && !codeChoice.model && !codeChoice.effort && !reviewChoice.model && !reviewChoice.effort)}
                  onClick={() =>
                    void persist({
                      codeModel: null,
                      codeEffort: null,
                      reviewModel: null,
                      reviewEffort: null,
                    })
                  }
                  className="mr-auto h-8 px-2.5 text-[12.5px]"
                >
                  Reset to default
                </Button>
                <Button variant="ghost" disabled={saving} onClick={closePopover} className="h-8 px-3 text-[12.5px]">
                  Cancel
                </Button>
                <Button
                  variant="primary"
                  disabled={saving}
                  onClick={() =>
                    void persist({
                      codeModel: codeChoice.model.trim() || null,
                      codeEffort: codeChoice.effort.trim() || null,
                      reviewModel: reviewChoice.model.trim() || null,
                      reviewEffort: reviewChoice.effort.trim() || null,
                    })
                  }
                  className="h-8 px-3 text-[12.5px]"
                >
                  {saving && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
                  Save
                </Button>
              </div>
            </>
          )}
        </div>
      )}
    </div>
  )
}
