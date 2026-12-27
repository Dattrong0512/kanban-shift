import { FileCode, Loader2, Lock, RefreshCw, ShieldCheck } from 'lucide-react'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { filterVisibleModels, formatModelName } from '../providers/ModelEffortPicker'
import { ModelNotice } from '../providers/ModelNotice'
import type { ProviderKind } from '../providers/providerApi'
import { ReasoningSegmented } from './ReasoningControl'
import { SegmentedToggle } from './SegmentedToggle'
import {
  effortsForModel,
  resolveEffectiveModel,
  resolveEffortForModel,
  type ProviderOption,
} from './teamState'
import { WorkersCard } from './WorkersCard'
import type { AgentChoice, StepTeam } from './workflowApi'

export interface PrimaryAgentConfig {
  provider: ProviderKind | ''
  model: string
  effort: string
  onProviderChange: (kind: ProviderKind) => void
  onModelChange: (model: string, nextEffort: string) => void
  onEffortChange: (effort: string) => void
  refreshing?: boolean
  onRefreshModels?: (kind: ProviderKind) => void
}

interface Props {
  kind: 'implementation' | 'codeReview'
  idPrefix: string
  team: StepTeam
  providers: readonly ProviderOption[]
  primary?: PrimaryAgentConfig
  disabled?: boolean
  onTeamChange: (next: StepTeam) => void
}

/**
 * One step section ("Implementation" or "Code Review") for Agent & options, Project team defaults, and the Ticket Agents dialog.
 */
export function StepTeamSection({
  kind,
  idPrefix,
  team,
  providers,
  primary,
  disabled = false,
  onTeamChange,
}: Props) {
  const isReview = kind === 'codeReview'
  const title = isReview ? 'Code Review' : 'Implementation'
  const Icon = isReview ? ShieldCheck : FileCode
  const isMulti = team.mode === 'multi'
  const agentLabel = isReview
    ? isMulti
      ? 'Lead reviewer'
      : 'Reviewer'
    : isMulti
      ? 'Lead agent'
      : 'Code agent'

  const providerEntry = primary?.provider ? providers.find((p) => p.kind === primary.provider) : undefined
  const visibleModels = providerEntry ? filterVisibleModels(providerEntry.models, providerEntry.kind) : []
  const otherOptions = providerEntry?.kind === 'claudeCode' ? visibleModels.filter((m) => m.older) : []
  const currentOptions = otherOptions.length > 0 ? visibleModels.filter((m) => !m.older) : visibleModels
  const modelOption = (model: (typeof visibleModels)[number]) => (
    <option key={model.id} value={model.id} title={model.description ?? model.id}>
      {formatModelName(model)}
    </option>
  )
  const effectiveModel = providerEntry ? resolveEffectiveModel(providerEntry, primary?.model) : undefined
  const efforts = effortsForModel(effectiveModel)
  const currentEffort = resolveEffortForModel(effectiveModel, primary?.effort)
  const selectedModelValue = visibleModels.some((m) => m.id === primary?.model)
    ? (primary?.model ?? '')
    : (effectiveModel?.id ?? '')

  const defaultWorkerTemplate: Partial<AgentChoice> | null = primary?.provider
    ? {
        provider: primary.provider,
        model: effectiveModel?.id ?? (primary.model || null),
        effort: currentEffort || null,
      }
    : null

  return (
    <section aria-label={title} className="@container flex min-w-0 flex-col gap-3 rounded-card border border-border bg-surface p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="flex items-center gap-2 text-heading font-semibold text-foreground">
          <Icon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          {title}
        </h3>
        {isReview && (
          <span className="inline-flex items-center gap-1 rounded-pill bg-muted px-2.5 py-0.5 text-meta font-medium text-foreground">
            <Lock aria-hidden="true" className="size-3 shrink-0 text-muted-foreground" />
            <span>Read-only</span>
          </span>
        )}
      </div>

      <SegmentedToggle
        label={`${title} agent mode`}
        options={[
          { value: 'single', label: 'Single agent' },
          { value: 'multi', label: 'Multi-agent' },
        ]}
        value={team.mode}
        disabled={disabled}
        onChange={(mode) => onTeamChange({ ...team, mode })}
      />

      {primary && (
        <div className="flex flex-col gap-2.5">
          <div className="flex items-center justify-between gap-2">
            <span className="inline-flex items-center gap-2 text-ui font-semibold text-foreground">
              {primary.provider && <AgentIcon provider={primary.provider} name={providerEntry?.displayName} className="size-4" />}
              {agentLabel}
            </span>
            {isMulti && (
              <span className="rounded-pill bg-muted px-2.5 py-0.5 text-meta font-medium text-foreground">Primary</span>
            )}
          </div>

          <div className="grid grid-cols-1 gap-2.5 @[360px]:grid-cols-2">
            <div className="flex min-w-0 flex-col gap-1">
              <label htmlFor={`${idPrefix}-provider`} className="text-meta font-medium text-muted-foreground">
                Provider
              </label>
              <select
                id={`${idPrefix}-provider`}
                aria-label={`${agentLabel} provider`}
                value={primary.provider}
                disabled={disabled}
                onChange={(e) => primary.onProviderChange(e.target.value as ProviderKind)}
                className="h-9 w-full min-w-0 rounded-control border border-field bg-card px-3 text-ui text-foreground disabled:opacity-50"
              >
                {!primary.provider && <option value="">No agent ready</option>}
                {providers.map((p) => (
                  <option key={p.kind} value={p.kind} disabled={p.needsSignIn}>
                    {p.displayName}{p.needsSignIn ? ' · Not signed in' : ''}
                  </option>
                ))}
              </select>
            </div>

            <div className="flex min-w-0 flex-col gap-1">
              <div className="flex items-center justify-between gap-1">
                <label htmlFor={`${idPrefix}-model`} className="text-meta font-medium text-muted-foreground">
                  Model
                </label>
                {primary.provider && primary.onRefreshModels && (
                  <button
                    type="button"
                    aria-label={`Refresh ${agentLabel.toLowerCase()} models`}
                    disabled={disabled || primary.refreshing}
                    onClick={() => primary.onRefreshModels?.(primary.provider as ProviderKind)}
                    className="inline-flex cursor-pointer items-center gap-1 text-meta text-link hover:underline disabled:opacity-50"
                  >
                    {primary.refreshing ? (
                      <Loader2 aria-hidden="true" className="size-3 animate-spin motion-reduce:animate-none" />
                    ) : (
                      <RefreshCw aria-hidden="true" className="size-3" />
                    )}
                    <span>{primary.refreshing ? 'Refreshing…' : 'Refresh'}</span>
                  </button>
                )}
              </div>
              <select
                id={`${idPrefix}-model`}
                aria-label={`${agentLabel} model`}
                value={selectedModelValue}
                title={providerEntry?.modelsUnavailableReason ?? effectiveModel?.description ?? undefined}
                disabled={disabled || visibleModels.length === 0}
                onChange={(e) => {
                  const nextId = e.target.value
                  const nextModel = resolveEffectiveModel(providerEntry, nextId)
                  const nextEffort = resolveEffortForModel(nextModel, primary.effort)
                  primary.onModelChange(nextId, nextEffort)
                }}
                className="h-9 w-full min-w-0 rounded-control border border-field bg-card px-3 text-ui text-foreground disabled:opacity-60"
              >
                {visibleModels.length === 0 ? (
                  <option value="">{providerEntry?.modelsUnavailableReason ? 'Models unavailable' : 'Default'}</option>
                ) : (
                  <>
                    {currentOptions.map(modelOption)}
                    {otherOptions.length > 0 && <optgroup label="Other models">{otherOptions.map(modelOption)}</optgroup>}
                  </>
                )}
              </select>
            </div>
          </div>

          <ReasoningSegmented
            ariaLabel={`${agentLabel} reasoning`}
            efforts={efforts}
            value={currentEffort}
            disabled={disabled}
            onChange={primary.onEffortChange}
          />

          <ModelNotice text={providerEntry?.modelNotice} />
        </div>
      )}

      {isMulti && (
        <WorkersCard
          kind={kind}
          idPrefix={`${idPrefix}-workers`}
          team={team}
          providers={providers}
          defaultWorkerTemplate={defaultWorkerTemplate}
          disabled={disabled}
          onChange={onTeamChange}
        />
      )}
    </section>
  )
}
