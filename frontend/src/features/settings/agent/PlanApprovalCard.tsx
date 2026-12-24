import { useEffect, useState } from 'react'
import { apiErrorMessage } from '../../../lib/api'
import { Card, CardTitle } from '../../../shared/ui'
import { getProjectWorkflowSettings, saveProjectWorkflowSettings, type ProjectWorkflowSettings } from '../../workflow/workflowApi'

/** D11: whether tickets of this project stop after Plan Review until the user approves the plan. */
export function PlanApprovalCard({ projectId }: { projectId: string }) {
  const [settings, setSettings] = useState<ProjectWorkflowSettings | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let active = true

    getProjectWorkflowSettings(projectId)
      .then((loaded) => {
        if (active) {
          setSettings(loaded)
        }
      })
      .catch((e: unknown) => {
        if (active) {
          setError(apiErrorMessage(e, 'Could not load the plan approval setting.'))
        }
      })

    return () => {
      active = false
    }
  }, [projectId])

  const save = async (next: boolean) => {
    setSaving(true)
    setError(null)

    try {
      // The server stores the whole object, so read it again: another card may have changed the rest.
      const current = await getProjectWorkflowSettings(projectId)
      setSettings(await saveProjectWorkflowSettings(projectId, { ...current, requirePlanApproval: next }))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save the plan approval setting.'))
    } finally {
      setSaving(false)
    }
  }

  return (
    <Card as="section" aria-label="Plan approval" padding="md">
      <div className="flex flex-col gap-2">
        <CardTitle>Plan approval</CardTitle>
        <label className="flex cursor-pointer items-start gap-2.5">
          <input
            type="checkbox"
            checked={settings?.requirePlanApproval ?? true}
            disabled={settings === null || saving}
            onChange={(e) => void save(e.target.checked)}
            className="mt-1 size-4 accent-primary"
          />
          <span className="flex flex-col">
            <span className="text-foreground">Require plan approval</span>
            <span className="text-muted-foreground">
              Stop after Plan Review until you approve the plan. When off, Implement starts as soon as the AI review passes.
            </span>
          </span>
        </label>
        {error && (
          <p role="alert" className="text-danger">
            {error}
          </p>
        )}
      </div>
    </Card>
  )
}
