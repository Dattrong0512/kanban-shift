import { Plus, X } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { filterVisibleModels, formatModelName } from '../providers/ModelEffortPicker'
import type { ProviderKind } from '../providers/providerApi'
import { ReasoningSelect } from './ReasoningControl'
import { SegmentedToggle } from './SegmentedToggle'
import {
  createDefaultWorker,
  effortsForModel,
  MAX_WORKERS,
  resolveEffectiveModel,
  resolveEffortForModel,
  type ProviderOption,
} from './teamState'
import type { AgentChoice, StepTeam } from './workflowApi'

const WORKER_COUNTS = Array.from({ length: MAX_WORKERS }, (_, index) => index + 1)

interface Props {
  kind: 'implementation' | 'codeReview'
  idPrefix: string
  team: StepTeam
  providers: readonly ProviderOption[]
  defaultWorkerTemplate?: Partial<AgentChoice> | null
  disabled?: boolean
  onChange: (next: StepTeam) => void
}

/** Multi-agent workers configuration card: Auto (1-10 max workers) or Manual (1-10 individual workers). */
export function WorkersCard({
  kind,
  idPrefix,
  team,
  providers,
  defaultWorkerTemplate,
  disabled = false,
  onChange,
}: Props) {
  const isReview = kind === 'codeReview'
  const heading = isReview ? 'Reviewer workers' : 'Workers'
  const caption = isReview
    ? 'Parallel review · Fresh sessions · Shared workspace'
    : 'Parallel execution · Separate worktrees · Shared context'
  const badgeText = team.selection === 'manual' ? `${team.workers.length}/${MAX_WORKERS}` : `Up to ${team.maxWorkers}`
  const workerNoun = isReview ? 'reviewer worker' : 'worker'

  const handleSelectionChange = (selection: 'auto' | 'manual') => {
    if (selection === team.selection) {
      return
    }

    if (selection === 'manual' && team.workers.length === 0) {
      onChange({
        ...team,
        selection,
        workers: [createDefaultWorker(providers, defaultWorkerTemplate)],
      })
      return
    }

    onChange({ ...team, selection })
  }

  const handleAddWorker = () => {
    if (team.workers.length >= MAX_WORKERS) {
      return
    }

    const template = team.workers[team.workers.length - 1] ?? defaultWorkerTemplate
    onChange({
      ...team,
      workers: [...team.workers, createDefaultWorker(providers, template)],
    })
  }

  const handleRemoveWorker = (index: number) => {
    if (team.workers.length <= 1) {
      return
    }

    onChange({
      ...team,
      workers: team.workers.filter((_, idx) => idx !== index),
    })
  }

  const updateWorker = (index: number, patch: AgentChoice) => {
    onChange({
      ...team,
      workers: team.workers.map((item, idx) => (idx === index ? patch : item)),
    })
  }

  const handleWorkerProviderChange = (index: number, providerKind: ProviderKind) => {
    const providerEntry = providers.find((p) => p.kind === providerKind)
    const effectiveModel = providerEntry ? resolveEffectiveModel(providerEntry.models, null) : undefined
    const effort = resolveEffortForModel(effectiveModel, null)

    updateWorker(index, {
      provider: providerKind,
      profileId: null,
      model: effectiveModel?.id ?? null,
      effort: effort || null,
    })
  }

  const handleWorkerModelChange = (index: number, worker: AgentChoice, modelId: string) => {
    const providerEntry = providers.find((p) => p.kind === worker.provider)
    const effectiveModel = providerEntry ? resolveEffectiveModel(providerEntry.models, modelId) : undefined
    const effort = resolveEffortForModel(effectiveModel, worker.effort)

    updateWorker(index, {
      ...worker,
      model: modelId || null,
      effort: effort || null,
    })
  }

  const handleWorkerEffortChange = (index: number, worker: AgentChoice, effort: string) => {
    updateWorker(index, {
      ...worker,
      effort: effort || null,
    })
  }

  return (
    <div className="flex flex-col gap-1.5">
      <div className="@container flex flex-col gap-3 rounded-card border border-border bg-surface p-3">
        <div className="flex items-center justify-between gap-2">
          <h4 className="text-ui font-semibold text-foreground">{heading}</h4>
          <span className="shrink-0 rounded-pill bg-muted px-2.5 py-0.5 text-meta font-medium text-foreground">
            {badgeText}
          </span>
        </div>

        <SegmentedToggle
          label={`${heading} selection`}
          options={[
            { value: 'auto', label: 'Auto' },
            { value: 'manual', label: 'Manual' },
          ]}
          value={team.selection}
          disabled={disabled}
          onChange={handleSelectionChange}
        />

        {team.selection === 'auto' ? (
          <div className="flex flex-col gap-2">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <label htmlFor={`${idPrefix}-max-workers`} className="text-ui text-foreground">
                Maximum workers
              </label>
              <select
                id={`${idPrefix}-max-workers`}
                aria-label={`${heading} maximum workers`}
                value={team.maxWorkers}
                disabled={disabled}
                onChange={(e) => onChange({ ...team, maxWorkers: Number(e.target.value) })}
                className="h-9 min-w-20 rounded-control border border-field bg-card px-3 text-ui text-foreground disabled:opacity-50"
              >
                {WORKER_COUNTS.map((count) => (
                  <option key={count} value={count}>
                    {count}
                  </option>
                ))}
              </select>
            </div>
            <p className="text-meta text-muted-foreground">
              Lead automatically selects providers, models, reasoning and task assignments.
            </p>
          </div>
        ) : (
          <div className="flex flex-col gap-3">
            <div className="flex justify-end">
              <Button
                variant="secondary"
                disabled={disabled || team.workers.length >= MAX_WORKERS || providers.length === 0}
                onClick={handleAddWorker}
                className="h-8 px-3 text-meta"
              >
                <Plus aria-hidden="true" className="size-3.5" />
                Add
              </Button>
            </div>

            <ol aria-label={`${heading} list`} className="flex flex-col gap-3">
              {team.workers.map((worker, index) => {
                const providerEntry = providers.find((p) => p.kind === worker.provider)
                const visibleModels = providerEntry ? filterVisibleModels(providerEntry.models) : []
                const effectiveModel = providerEntry ? resolveEffectiveModel(providerEntry.models, worker.model) : undefined
                const efforts = effortsForModel(effectiveModel)
                const currentEffort = resolveEffortForModel(effectiveModel, worker.effort)
                const modelValue = visibleModels.some((m) => m.id === worker.model)
                  ? (worker.model ?? '')
                  : (effectiveModel?.id ?? '')
                const removeLabel = `Remove ${workerNoun} ${index + 1}`

                return (
                  <li key={`${idPrefix}-worker-${index}`} className="flex flex-col gap-2">
                    <div className="grid grid-cols-1 gap-2 @[420px]:grid-cols-[minmax(0,1fr)_minmax(0,1fr)_auto] @[420px]:items-center">
                      <select
                        aria-label={`${heading} ${index + 1} provider`}
                        value={worker.provider}
                        disabled={disabled}
                        onChange={(e) => handleWorkerProviderChange(index, e.target.value as ProviderKind)}
                        className="h-9 w-full min-w-0 rounded-control border border-field bg-card px-3 text-ui text-foreground disabled:opacity-50"
                      >
                        {!providerEntry && <option value={worker.provider}>{worker.provider}</option>}
                        {providers.map((p) => (
                          <option key={p.kind} value={p.kind} disabled={p.needsSignIn}>
                            {p.displayName}{p.needsSignIn ? ' · Not signed in' : ''}
                          </option>
                        ))}
                      </select>

                      <select
                        aria-label={`${heading} ${index + 1} model`}
                        value={modelValue}
                        disabled={disabled || visibleModels.length === 0}
                        onChange={(e) => handleWorkerModelChange(index, worker, e.target.value)}
                        className="h-9 w-full min-w-0 rounded-control border border-field bg-card px-3 text-ui text-foreground disabled:opacity-60"
                      >
                        {visibleModels.length === 0 ? (
                          <option value="">Default</option>
                        ) : (
                          visibleModels.map((m) => (
                            <option key={m.id} value={m.id} title={m.id}>
                              {formatModelName(m)}
                            </option>
                          ))
                        )}
                      </select>

                      <button
                        type="button"
                        aria-label={removeLabel}
                        title={removeLabel}
                        disabled={disabled || team.workers.length <= 1}
                        onClick={() => handleRemoveWorker(index)}
                        className="inline-flex size-8 shrink-0 cursor-pointer items-center justify-center justify-self-end rounded-pill text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
                      >
                        <X aria-hidden="true" className="size-4" />
                      </button>
                    </div>

                    <ReasoningSelect
                      id={`${idPrefix}-worker-${index}-reasoning`}
                      ariaLabel={`${heading} ${index + 1} reasoning`}
                      efforts={efforts}
                      value={currentEffort}
                      disabled={disabled}
                      onChange={(nextEffort) => handleWorkerEffortChange(index, worker, nextEffort)}
                    />
                  </li>
                )
              })}
            </ol>
          </div>
        )}
      </div>

      <p className="text-meta text-muted-foreground">{caption}</p>
    </div>
  )
}
