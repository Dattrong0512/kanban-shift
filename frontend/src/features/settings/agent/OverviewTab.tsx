import { useEffect, useState } from 'react'
import { Loader2, RefreshCw, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS, Field } from '../../../shared/ui'
import { apiErrorMessage } from '../../../lib/api'
import type { ProviderKind } from '../../providers/providerApi'
import {
  PREVIEW_PROVIDERS,
  PREVIEW_WORKFLOW_STEPS,
  fetchAgentConfigPreview,
  type AgentConfigPreview,
  type WorkflowStepId,
} from './OverviewPreviewApi'
import {
  HooksSection,
  McpToolsSection,
  MemorySection,
  PermissionsSection,
  SkillCatalogSection,
  VerificationSection,
} from './OverviewSections'
import type { AgentOverviewTabProps } from './types'

interface PreviewState {
  key: string
  data: AgentConfigPreview | null
  error: string | null
}

/**
 * Settings -> AI agent -> Overview: live read-only preview of the effective configuration
 * (skill catalog + budget, hooks, approval & permissions, MCP tools, and memory count)
 * resolved for a chosen workflow step and provider.
 */
export interface OverviewTabProps extends AgentOverviewTabProps {
  repositoryRuleIds?: ReadonlySet<string>
  onRefreshRepositoryRules?: () => void
}

export function OverviewTab({ projectId, projectName, onSelectTab, repositoryRuleIds, onRefreshRepositoryRules }: OverviewTabProps) {
  const [step, setStep] = useState<WorkflowStepId>('plan')
  const [provider, setProvider] = useState<ProviderKind>('codex')
  const [reloadToken, setReloadToken] = useState(0)
  const [state, setState] = useState<PreviewState>({ key: '', data: null, error: null })

  const requestKey = `${projectId}:${step}:${provider}:${reloadToken}`
  const loading = state.key !== requestKey
  const error = state.key === requestKey ? state.error : null
  const preview = state.data

  useEffect(() => {
    const controller = new AbortController()
    let active = true

    fetchAgentConfigPreview(projectId, step, provider, controller.signal)
      .then((next) => {
        if (!active || controller.signal.aborted) {
          return
        }

        setState({ key: requestKey, data: next, error: null })
      })
      .catch((err: unknown) => {
        if (!active || controller.signal.aborted) {
          return
        }

        if (err instanceof DOMException && err.name === 'AbortError') {
          return
        }

        setState({
          key: requestKey,
          data: null,
          error: apiErrorMessage(err, 'Could not load the effective configuration preview.'),
        })
      })

    return () => {
      active = false
      controller.abort()
    }
  }, [projectId, step, provider, requestKey])

  const handleRefresh = () => {
    setReloadToken((value) => value + 1)
    onRefreshRepositoryRules?.()
  }

  return (
    <section aria-label="Overview" data-project-id={projectId} aria-busy={loading} className="flex max-w-[920px] flex-col gap-4">
      <Card padding="none">
        <CardHeader className="flex-wrap">
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Overview</CardTitle>
            <p className="text-[13px] text-muted-foreground">
              Effective configuration preview{projectName ? ` for ${projectName}` : ' for this project'}. Inspect what an agent receives for any step and provider.
            </p>
          </div>
          <Button variant="secondary" disabled={loading} onClick={handleRefresh}>
            <RefreshCw aria-hidden="true" className={loading ? 'size-4 animate-spin motion-reduce:animate-none' : 'size-4'} />
            Refresh
          </Button>
        </CardHeader>

        <div className="flex flex-wrap items-end gap-3 p-4">
          <Field id="overview-workflow-step" label="Workflow step" className="min-w-0 flex-1 sm:max-w-[240px]">
            <select
              value={step}
              onChange={(event) => setStep(event.target.value as WorkflowStepId)}
              className={FIELD_INPUT_CLASS}
            >
              {PREVIEW_WORKFLOW_STEPS.map((option) => (
                <option key={option.value} value={option.value}>
                  {option.label}
                </option>
              ))}
            </select>
          </Field>

          <Field id="overview-provider" label="Provider" className="min-w-0 flex-1 sm:max-w-[240px]">
            <select
              value={provider}
              onChange={(event) => setProvider(event.target.value as ProviderKind)}
              className={FIELD_INPUT_CLASS}
            >
              {PREVIEW_PROVIDERS.map((option) => (
                <option key={option.value} value={option.value}>
                  {option.label}
                </option>
              ))}
            </select>
          </Field>

          {loading && preview !== null && (
            <div role="status" className="inline-flex h-9 items-center gap-2 text-[13px] text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none text-running" />
              <span>Updating preview...</span>
            </div>
          )}
        </div>
      </Card>

      {loading && preview === null && (
        <Card padding="md">
          <div role="status" className="flex items-center gap-2 text-[14px] text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none text-running" />
            <span>Loading preview...</span>
          </div>
        </Card>
      )}

      {error && (
        <Card padding="md">
          <div role="alert" className="flex flex-wrap items-center justify-between gap-3">
            <div className="flex items-center gap-2 text-[14px] text-danger">
              <XCircle aria-hidden="true" className="size-4 shrink-0" />
              <span>{error}</span>
            </div>
            <Button variant="secondary" onClick={handleRefresh}>
              <RefreshCw aria-hidden="true" className="size-4" />
              Retry
            </Button>
          </div>
        </Card>
      )}

      {!error && preview && (
        <>
          <SkillCatalogSection skills={preview.skills} repositoryRuleIds={repositoryRuleIds} onSelectTab={onSelectTab} />
          <HooksSection hooks={preview.hooks} repositoryRuleIds={repositoryRuleIds} onSelectTab={onSelectTab} />
          <PermissionsSection permissions={preview.permissions} provider={preview.provider} onSelectTab={onSelectTab} />
          <McpToolsSection mcpTools={preview.mcpTools} onSelectTab={onSelectTab} />
          <MemorySection memory={preview.memory} onSelectTab={onSelectTab} />
          <VerificationSection step={preview.step} onSelectTab={onSelectTab} />
        </>
      )}
    </section>
  )
}
