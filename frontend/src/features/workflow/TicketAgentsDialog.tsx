import { useEffect, useId, useState, type FormEvent } from 'react'
import { createPortal } from 'react-dom'
import { Loader2, Save, Users, X, XCircle } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import type { ProviderKind } from '../providers/providerApi'
import { StepTeamSection } from './StepTeamSection'
import {
  createDefaultTeam,
  defaultEffortForModel,
  loadTeamProviders,
  normalizeTeam,
  resolveEffectiveModel,
  resolveEffortForModel,
  type ProviderOption,
} from './teamState'
import { TeamSummaryFooter } from './TeamSummary'
import {
  changeReviewer,
  getWorkflow,
  saveTicketTeam,
  switchLead,
  type AgentChoice,
  type Team,
  type Workflow,
} from './workflowApi'

interface Props {
  open: boolean
  ticketId: string
  onClose: () => void
  onSaved?: (workflow: Workflow) => void
}

interface AgentSelection {
  provider: ProviderKind | ''
  profileId: string | null
  model: string
  effort: string
}

function sameChoice(a: AgentSelection, b: AgentSelection): boolean {
  return a.provider === b.provider && a.profileId === b.profileId && a.model === b.model && a.effort === b.effort
}

function toAgentChoice(sel: AgentSelection, providers: readonly ProviderOption[]): AgentChoice | null {
  if (!sel.provider) {
    return null
  }

  const entry = providers.find((p) => p.kind === sel.provider)
  const modelObj = entry ? resolveEffectiveModel(entry.models, sel.model) : undefined
  const effort = resolveEffortForModel(modelObj, sel.effort)

  return {
    provider: sel.provider,
    profileId: sel.profileId,
    model: sel.model || null,
    effort: effort || null,
  }
}

/**
 * Small dialog opened from the Ticket Workspace to adjust the ticket's agents and team before steps run.
 * Displays 409 `step_running` errors from the backend inline without closing.
 */
export function TicketAgentsDialog({ open, ticketId, onClose, onSaved }: Props) {
  const titleId = useId()
  const [loadedKey, setLoadedKey] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [codeProviders, setCodeProviders] = useState<ProviderOption[]>([])
  const [reviewProviders, setReviewProviders] = useState<ProviderOption[]>([])
  const [team, setTeam] = useState<Team>(() => createDefaultTeam())
  const [initialTeamJson, setInitialTeamJson] = useState('')
  const [lead, setLead] = useState<AgentSelection>({ provider: '', profileId: null, model: '', effort: '' })
  const [initialLead, setInitialLead] = useState<AgentSelection>({ provider: '', profileId: null, model: '', effort: '' })
  const [reviewer, setReviewer] = useState<AgentSelection>({ provider: '', profileId: null, model: '', effort: '' })
  const [initialReviewer, setInitialReviewer] = useState<AgentSelection>({ provider: '', profileId: null, model: '', effort: '' })

  const { dialogRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open, busy: saving, onCancel: onClose })
  const requestKey = open ? ticketId : null
  const loading = requestKey !== null && loadedKey !== requestKey

  useEffect(() => {
    if (!requestKey) {
      return undefined
    }

    let cancelled = false

    Promise.all([getWorkflow(requestKey), loadTeamProviders()])
      .then(([wf, loadedProviders]) => {
        if (cancelled) {
          return
        }

        setError(null)
        setCodeProviders(loadedProviders.codeProviders)
        setReviewProviders(loadedProviders.reviewProviders)

        const normalizedTeam = normalizeTeam(wf.team)
        setTeam(normalizedTeam)
        setInitialTeamJson(JSON.stringify(normalizedTeam))

        const leadProvider = (wf.lead?.selected.provider ?? wf.codeProvider ?? '') as ProviderKind | ''
        const leadModel = wf.lead?.selected.model ?? wf.codeModel ?? ''
        const leadEntry = loadedProviders.codeProviders.find((p) => p.kind === leadProvider)
        const leadEffModel = leadEntry ? resolveEffectiveModel(leadEntry.models, leadModel) : undefined
        const leadEffort = resolveEffortForModel(leadEffModel, wf.lead?.selected.effort ?? wf.codeEffort)
        const leadState: AgentSelection = {
          provider: leadProvider,
          profileId: wf.lead?.selected.profileId ?? null,
          model: leadModel,
          effort: leadEffort,
        }
        setLead(leadState)
        setInitialLead(leadState)

        const revProvider = (wf.reviewProvider ?? leadProvider) as ProviderKind | ''
        const revModel = wf.reviewModel ?? ''
        const revEntry =
          loadedProviders.reviewProviders.find((p) => p.kind === revProvider) ??
          loadedProviders.codeProviders.find((p) => p.kind === revProvider)
        const revEffModel = revEntry ? resolveEffectiveModel(revEntry.models, revModel) : undefined
        const revEffort = resolveEffortForModel(revEffModel, wf.reviewEffort)
        const revState: AgentSelection = {
          provider: revProvider,
          profileId: null,
          model: revModel,
          effort: revEffort,
        }
        setReviewer(revState)
        setInitialReviewer(revState)
        setLoadedKey(requestKey)
      })
      .catch((e: unknown) => {
        if (!cancelled) {
          setError(apiErrorMessage(e, 'Could not load ticket agents.'))
          setLoadedKey(requestKey)
        }
      })

    return () => {
      cancelled = true
    }
  }, [requestKey])

  if (!open) {
    return null
  }

  const handleLeadProviderChange = (provider: ProviderKind) => {
    const entry = codeProviders.find((p) => p.kind === provider)
    const model = entry ? resolveEffectiveModel(entry.models, '') : undefined
    setLead({ provider, profileId: null, model: '', effort: defaultEffortForModel(model) })
  }

  const handleReviewerProviderChange = (provider: ProviderKind) => {
    const entry = reviewProviders.find((p) => p.kind === provider) ?? codeProviders.find((p) => p.kind === provider)
    const model = entry ? resolveEffectiveModel(entry.models, '') : undefined
    setReviewer({ provider, profileId: null, model: '', effort: defaultEffortForModel(model) })
  }

  const handleSubmit = async (event: FormEvent) => {
    event.preventDefault()

    if (saving || loading) {
      return
    }

    setSaving(true)
    setError(null)

    try {
      let updated: Workflow | null = null
      const leadChanged = !sameChoice(lead, initialLead)
      const reviewerChanged = !sameChoice(reviewer, initialReviewer)
      const teamChanged = JSON.stringify(team) !== initialTeamJson

      if (leadChanged) {
        const nextLead = toAgentChoice(lead, codeProviders)

        if (nextLead) {
          updated = await switchLead(ticketId, nextLead)
        }
      }

      if (reviewerChanged) {
        const nextReviewer = toAgentChoice(reviewer, reviewProviders)

        if (nextReviewer) {
          updated = await changeReviewer(ticketId, nextReviewer)
        }
      }

      if (teamChanged || (!leadChanged && !reviewerChanged)) {
        updated = await saveTicketTeam(ticketId, team)
      }

      if (updated) {
        onSaved?.(updated)
      }

      onClose()
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not update ticket agents.'))
    } finally {
      setSaving(false)
    }
  }

  return createPortal(
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget && !saving) {
          onClose()
        }
      }}
    >
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        className="flex max-h-[90vh] w-full max-w-xl flex-col gap-4 overflow-y-auto rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            <Users aria-hidden="true" className="size-5 shrink-0 text-primary" />
            <h2 id={titleId} className="font-serif text-title font-medium leading-snug text-foreground">
              Agents
            </h2>
          </div>
          <Button variant="icon" aria-label="Close agents dialog" disabled={saving} onClick={onClose} className="size-8 shrink-0">
            <X aria-hidden="true" className="size-4" />
          </Button>
        </div>

        {error && (
          <p role="alert" className="flex items-start gap-2 rounded-card border border-danger/40 bg-danger/10 px-3 py-2 text-meta text-danger">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}

        {loading ? (
          <div role="status" className="flex items-center gap-2 py-6 text-ui text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin text-running motion-reduce:animate-none" />
            <span>Loading agents…</span>
          </div>
        ) : (
          <form onSubmit={(e) => void handleSubmit(e)} aria-label="Ticket agents" className="flex flex-col gap-4">
            <StepTeamSection
              kind="implementation"
              idPrefix={`ticket-${ticketId}-impl`}
              team={team.implementation}
              providers={codeProviders}
              disabled={saving}
              onTeamChange={(implementation) => setTeam((prev) => ({ ...prev, implementation }))}
              primary={{
                provider: lead.provider,
                model: lead.model,
                effort: lead.effort,
                onProviderChange: handleLeadProviderChange,
                onModelChange: (model, effort) => setLead((prev) => ({ ...prev, model, effort })),
                onEffortChange: (effort) => setLead((prev) => ({ ...prev, effort })),
              }}
            />

            <div className="border-t border-border pt-4">
              <StepTeamSection
                kind="codeReview"
                idPrefix={`ticket-${ticketId}-review`}
                team={team.codeReview}
                providers={reviewProviders}
                disabled={saving}
                onTeamChange={(codeReview) => setTeam((prev) => ({ ...prev, codeReview }))}
                primary={{
                  provider: reviewer.provider,
                  model: reviewer.model,
                  effort: reviewer.effort,
                  onProviderChange: handleReviewerProviderChange,
                  onModelChange: (model, effort) => setReviewer((prev) => ({ ...prev, model, effort })),
                  onEffortChange: (effort) => setReviewer((prev) => ({ ...prev, effort })),
                }}
              />
            </div>

            <TeamSummaryFooter team={team} />

            <div className="flex items-center justify-end gap-2 pt-1">
              <Button variant="ghost" disabled={saving} onClick={onClose}>
                Cancel
              </Button>
              <Button type="submit" variant="primary" disabled={saving}>
                {saving ? (
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                ) : (
                  <Save aria-hidden="true" className="size-4" />
                )}
                Save
              </Button>
            </div>
          </form>
        )}
      </section>
    </div>,
    document.body,
  )
}
