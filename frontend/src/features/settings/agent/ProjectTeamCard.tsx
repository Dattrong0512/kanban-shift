import { useEffect, useState, type FormEvent } from 'react'
import { Loader2, Save } from 'lucide-react'
import { apiErrorMessage } from '../../../lib/api'
import { Button, Card, CardHeader, CardTitle } from '../../../shared/ui'
import { FormFeedback } from '../../../shared/ui/FormFeedback'
import type { ProviderKind } from '../../providers/providerApi'
import { StepTeamSection, type PrimaryAgentConfig } from '../../workflow/StepTeamSection'
import { createDefaultTeam, loadTeamProviders, normalizeTeam, savedChoice, type ProviderOption } from '../../workflow/teamState'
import { TeamSummaryFooter } from '../../workflow/TeamSummary'
import {
  getProjectTeam,
  getProjectWorkflowDefaults,
  saveProjectTeam,
  saveProjectWorkflowDefaults,
  type ProjectWorkflowDefaults,
  type Team,
} from '../../workflow/workflowApi'

interface Lead {
  provider: ProviderKind | ''
  profileId: string | null
  model: string
  effort: string
}

interface Agents {
  team: Team
  code: Lead
  review: Lead
}

const NO_LEAD: Lead = { provider: '', profileId: null, model: '', effort: '' }

function leadOf(
  providers: readonly ProviderOption[],
  wanted: ProviderKind | '' | null | undefined,
  saved?: { profileId?: string | null; model?: string | null; effort?: string | null },
): Lead {
  const entry = providers.find((p) => p.kind === wanted) ?? providers.find((p) => !p.needsSignIn)

  if (!entry) {
    return NO_LEAD
  }

  const mine = entry.kind === wanted ? saved : undefined
  return { provider: entry.kind, profileId: mine?.profileId ?? null, ...savedChoice(entry, mine?.model, mine?.effort) }
}

function toDefaults(code: Lead, review: Lead): ProjectWorkflowDefaults | null {
  if (!code.provider) {
    return null
  }

  return {
    codeProvider: code.provider,
    codeProfileId: code.profileId,
    codeModel: code.model || null,
    codeEffort: code.effort || null,
    reviewProvider: review.provider || null,
    reviewProfileId: review.profileId,
    reviewModel: review.model || null,
    reviewEffort: review.effort || null,
  }
}

/** D38: the agents that new tickets of a project start with. Each ticket can have its own. */
export function ProjectTeamCard({ projectId }: { projectId: string }) {
  const [agents, setAgents] = useState<Agents>(() => ({ team: createDefaultTeam(), code: NO_LEAD, review: NO_LEAD }))
  const [savedJson, setSavedJson] = useState('')
  const [codeProviders, setCodeProviders] = useState<ProviderOption[]>([])
  const [reviewProviders, setReviewProviders] = useState<ProviderOption[]>([])
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<string | null>(null)

  useEffect(() => {
    let active = true

    Promise.all([getProjectTeam(projectId), loadTeamProviders(), getProjectWorkflowDefaults(projectId)])
      .then(([loadedTeam, loadedProviders, defaults]) => {
        if (!active) {
          return
        }

        const code = leadOf(loadedProviders.codeProviders, defaults?.codeProvider, {
          profileId: defaults?.codeProfileId,
          model: defaults?.codeModel,
          effort: defaults?.codeEffort,
        })
        const review = leadOf(loadedProviders.reviewProviders, defaults?.reviewProvider ?? code.provider, {
          profileId: defaults?.reviewProfileId,
          model: defaults?.reviewModel,
          effort: defaults?.reviewEffort,
        })
        const loaded = { team: normalizeTeam(loadedTeam), code, review }
        setAgents(loaded)
        setSavedJson(JSON.stringify(loaded))
        setCodeProviders(loadedProviders.codeProviders)
        setReviewProviders(loadedProviders.reviewProviders)
        setError(null)
      })
      .catch((e: unknown) => {
        if (active) {
          setError(apiErrorMessage(e, 'Could not load the default agents.'))
        }
      })
      .finally(() => {
        if (active) {
          setLoading(false)
        }
      })

    return () => {
      active = false
    }
  }, [projectId])

  const busy = loading || saving
  const dirty = savedJson !== '' && JSON.stringify(agents) !== savedJson

  const change = (next: (current: Agents) => Agents) => {
    setStatus(null)
    setAgents(next)
  }

  const primaryOf = (role: 'code' | 'review', providers: readonly ProviderOption[]): PrimaryAgentConfig => ({
    provider: agents[role].provider,
    model: agents[role].model,
    effort: agents[role].effort,
    onProviderChange: (kind) => change((prev) => ({ ...prev, [role]: leadOf(providers, kind) })),
    onModelChange: (model, effort) => change((prev) => ({ ...prev, [role]: { ...prev[role], model, effort } })),
    onEffortChange: (effort) => change((prev) => ({ ...prev, [role]: { ...prev[role], effort } })),
  })

  const handleSave = async (event: FormEvent) => {
    event.preventDefault()

    if (busy) {
      return
    }

    setSaving(true)
    setError(null)
    setStatus(null)

    try {
      const team = normalizeTeam(await saveProjectTeam(projectId, agents.team))
      const defaults = toDefaults(agents.code, agents.review)

      if (defaults) {
        await saveProjectWorkflowDefaults(projectId, defaults)
      }

      const saved = { ...agents, team }
      setAgents(saved)
      setSavedJson(JSON.stringify(saved))
      setStatus('Saved the default agents.')
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save the default agents.'))
    } finally {
      setSaving(false)
    }
  }

  return (
    <Card as="section" aria-label="Default agents" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle>Default agents</CardTitle>
          <p className="text-ui text-muted-foreground">New tickets of this project start with these agents. You can change them for each ticket.</p>
        </div>
      </CardHeader>

      <form onSubmit={(e) => void handleSave(e)} aria-label="Default agents form" className="flex flex-col gap-4 p-4">
        <StepTeamSection
          kind="implementation"
          idPrefix={`project-${projectId}-impl`}
          team={agents.team.implementation}
          providers={codeProviders}
          primary={primaryOf('code', codeProviders)}
          disabled={busy}
          onTeamChange={(implementation) => change((prev) => ({ ...prev, team: { ...prev.team, implementation } }))}
        />

        <div className="border-t border-border pt-4">
          <StepTeamSection
            kind="codeReview"
            idPrefix={`project-${projectId}-review`}
            team={agents.team.codeReview}
            providers={reviewProviders}
            primary={primaryOf('review', reviewProviders)}
            disabled={busy}
            onTeamChange={(codeReview) => change((prev) => ({ ...prev, team: { ...prev.team, codeReview } }))}
          />
        </div>

        <TeamSummaryFooter team={agents.team} />

        <div className="flex flex-wrap items-center gap-2">
          <Button type="submit" variant="primary" disabled={busy || !dirty}>
            {saving ? (
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            ) : (
              <Save aria-hidden="true" className="size-4" />
            )}
            Save agents
          </Button>
        </div>

        <FormFeedback error={error} status={status} />
      </form>
    </Card>
  )
}
