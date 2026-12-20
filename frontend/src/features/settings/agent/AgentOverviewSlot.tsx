import { useCallback, useEffect, useState } from 'react'
import { fetchAutomation } from './automationApi'
import { OverviewTab } from './OverviewTab'
import type { AgentOverviewTabProps } from './types'

const EMPTY_IDS: ReadonlySet<string> = new Set()

/**
 * Mount slot for the AI agent Overview tab.
 * Resolves repository-backed rule IDs (`sourceHash !== null`) so Overview scope badges match Skills and Hooks item rows.
 */
export function AgentOverviewSlot({ projectId, projectName, onSelectTab }: AgentOverviewTabProps) {
  const [repositoryRuleIds, setRepositoryRuleIds] = useState<ReadonlySet<string>>(EMPTY_IDS)
  const [reloadToken, setReloadToken] = useState(0)

  const handleRefreshRepositoryRules = useCallback(() => {
    setReloadToken((v) => v + 1)
  }, [])

  useEffect(() => {
    let active = true

    fetchAutomation(projectId)
      .then((overview) => {
        if (!active) {
          return
        }

        const ids = new Set<string>()

        for (const entry of overview.rules) {
          if (entry.rule.sourceHash !== null) {
            ids.add(entry.id)
          }
        }

        setRepositoryRuleIds(ids)
      })
      .catch(() => {
        if (active) {
          setRepositoryRuleIds(EMPTY_IDS)
        }
      })

    return () => {
      active = false
    }
  }, [projectId, reloadToken])

  return (
    <OverviewTab
      projectId={projectId}
      projectName={projectName}
      onSelectTab={onSelectTab}
      repositoryRuleIds={repositoryRuleIds}
      onRefreshRepositoryRules={handleRefreshRepositoryRules}
    />
  )
}
