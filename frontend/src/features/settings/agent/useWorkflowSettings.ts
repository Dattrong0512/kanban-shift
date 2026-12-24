import { useCallback, useEffect, useState } from 'react'
import { apiErrorMessage } from '../../../lib/api'
import { getProjectWorkflowSettings, saveProjectWorkflowSettings, type ProjectWorkflowSettings } from '../../workflow/workflowApi'

/** The workflow settings of a project, with a save that changes only the given values. */
export function useWorkflowSettings(projectId: string) {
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
          setError(apiErrorMessage(e, 'Could not load the workflow settings.'))
        }
      })

    return () => {
      active = false
    }
  }, [projectId])

  const save = useCallback(
    async (change: Partial<ProjectWorkflowSettings>) => {
      setSaving(true)
      setError(null)

      try {
        // The server stores the whole object, so read it again: another card may have changed the rest.
        const current = await getProjectWorkflowSettings(projectId)
        setSettings(await saveProjectWorkflowSettings(projectId, { ...current, ...change }))
      } catch (e) {
        setError(apiErrorMessage(e, 'Could not save the workflow settings.'))
      } finally {
        setSaving(false)
      }
    },
    [projectId],
  )

  return { settings, saving, error, save }
}
