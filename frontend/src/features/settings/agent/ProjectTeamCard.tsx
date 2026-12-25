import { useEffect, useState, type FormEvent } from 'react'
import { Loader2, Save } from 'lucide-react'
import { apiErrorMessage } from '../../../lib/api'
import { Button, Card, CardHeader, CardTitle } from '../../../shared/ui'
import { FormFeedback } from '../../../shared/ui/FormFeedback'
import { StepTeamSection } from '../../workflow/StepTeamSection'
import { createDefaultTeam, loadTeamProviders, normalizeTeam, type ProviderOption } from '../../workflow/teamState'
import { TeamSummaryFooter } from '../../workflow/TeamSummary'
import { getProjectTeam, saveProjectTeam, type Team } from '../../workflow/workflowApi'

/** D38: per-project default single/multi-agent team for Implementation and Code Review. */
export function ProjectTeamCard({ projectId }: { projectId: string }) {
  const [team, setTeam] = useState<Team>(() => createDefaultTeam())
  const [savedJson, setSavedJson] = useState<string>(() => JSON.stringify(createDefaultTeam()))
  const [codeProviders, setCodeProviders] = useState<ProviderOption[]>([])
  const [reviewProviders, setReviewProviders] = useState<ProviderOption[]>([])
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<string | null>(null)

  useEffect(() => {
    let active = true

    Promise.all([getProjectTeam(projectId), loadTeamProviders()])
      .then(([loadedTeam, loadedProviders]) => {
        if (!active) {
          return
        }

        const normalized = normalizeTeam(loadedTeam)
        setTeam(normalized)
        setSavedJson(JSON.stringify(normalized))
        setCodeProviders(loadedProviders.codeProviders)
        setReviewProviders(loadedProviders.reviewProviders)
        setError(null)
      })
      .catch((e: unknown) => {
        if (active) {
          setError(apiErrorMessage(e, 'Could not load the default agent team.'))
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

  const dirty = JSON.stringify(team) !== savedJson

  const handleSave = async (event: FormEvent) => {
    event.preventDefault()

    if (saving || loading) {
      return
    }

    setSaving(true)
    setError(null)
    setStatus(null)

    try {
      const saved = normalizeTeam(await saveProjectTeam(projectId, team))
      setTeam(saved)
      setSavedJson(JSON.stringify(saved))
      setStatus('Saved default agent team.')
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save the default agent team.'))
    } finally {
      setSaving(false)
    }
  }

  return (
    <Card as="section" aria-label="Default agent team" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle>Default agent team</CardTitle>
          <p className="text-ui text-muted-foreground">
            Choose whether new tickets in this project start with a single agent or a multi-agent team.
          </p>
        </div>
      </CardHeader>

      <form onSubmit={(e) => void handleSave(e)} aria-label="Default agent team form" className="flex flex-col gap-4 p-4">
        <StepTeamSection
          kind="implementation"
          idPrefix={`project-${projectId}-impl`}
          team={team.implementation}
          providers={codeProviders}
          disabled={loading || saving}
          onTeamChange={(implementation) => {
            setStatus(null)
            setTeam((prev) => ({ ...prev, implementation }))
          }}
        />

        <div className="border-t border-border pt-4">
          <StepTeamSection
            kind="codeReview"
            idPrefix={`project-${projectId}-review`}
            team={team.codeReview}
            providers={reviewProviders}
            disabled={loading || saving}
            onTeamChange={(codeReview) => {
              setStatus(null)
              setTeam((prev) => ({ ...prev, codeReview }))
            }}
          />
        </div>

        <TeamSummaryFooter team={team} />

        <div className="flex flex-wrap items-center gap-2">
          <Button type="submit" variant="primary" disabled={loading || saving || !dirty}>
            {saving ? (
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            ) : (
              <Save aria-hidden="true" className="size-4" />
            )}
            Save team
          </Button>
        </div>

        <FormFeedback error={error} status={status} />
      </form>
    </Card>
  )
}
