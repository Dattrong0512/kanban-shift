import { useEffect, useMemo, useRef, useState } from 'react'
import { Check, Clock } from 'lucide-react'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { formatShortModel } from '../agents/agentApi'
import { terminalProviderLabel } from '../agents/terminalApi'
import { effortLabel, filterVisibleModels } from '../providers/ModelEffortPicker'
import { ModelNotice } from '../providers/ModelNotice'
import { isProviderReady, type ProviderKind, type ProviderModel, type ProviderStatus } from '../providers/providerApi'
import type { AgentChoice } from '../workflow/workflowApi'
import { formatPendingAgentLabel, resolveShortModelLabel } from './providerDisplay'

export interface ModelEffortPopoverProps {
  provider: ProviderKind
  providers: readonly ProviderStatus[]
  model: string | null
  effort: string | null
  /** Pending Lead change that applies on the next turn while the current turn still runs. */
  pendingNext?: AgentChoice | null
  disabled?: boolean
  open?: boolean
  onOpenChange?: (open: boolean) => void
  onChange: (next: { provider: ProviderKind; model: string; effort: string }) => void
}

interface DraftSelection {
  provider: ProviderKind
  model: string
  effort: string
}

function defaultModelFor(models: readonly ProviderModel[]): ProviderModel | undefined {
  return models.find((m) => m.isDefault) ?? models[0]
}

function supportedEffortsFor(model: ProviderModel | undefined): readonly string[] {
  if (!model?.efforts || model.efforts.length === 0) {
    return []
  }

  return model.efforts
}

function resolveEffortForModel(model: ProviderModel | undefined, preferred: string | null | undefined): string {
  const supported = supportedEffortsFor(model)

  if (supported.length === 0) {
    return ''
  }

  const trimmed = preferred?.trim() ?? ''

  if (trimmed && supported.includes(trimmed)) {
    return trimmed
  }

  if (model?.defaultEffort && supported.includes(model.defaultEffort)) {
    return model.defaultEffort
  }

  return supported[0] ?? ''
}

function buildInitialDraft(
  baseProvider: ProviderKind,
  baseModel: string | null | undefined,
  baseEffort: string | null | undefined,
  providers: readonly ProviderStatus[],
): DraftSelection {
  const status = providers.find((item) => item.kind === baseProvider)
  const visible = filterVisibleModels(status?.models ?? [], status?.kind)
  const trimmedModel = baseModel?.trim() ?? ''
  const matchedModel = trimmedModel
    ? (visible.find((m) => m.id === trimmedModel || m.id.toLowerCase() === trimmedModel.toLowerCase()) ?? null)
    : null
  const activeModel = matchedModel ?? defaultModelFor(visible)
  const resolvedModelId = matchedModel ? matchedModel.id : (trimmedModel || activeModel?.id || '')
  const resolvedEffort = resolveEffortForModel(activeModel, baseEffort)
  return {
    provider: baseProvider,
    model: resolvedModelId,
    effort: resolvedEffort,
  }
}

/**
 * Compact toolbar model selector (`[icon] Opus 5.6 · High`) with optional pending next-turn indicator.
 * Clicking opens a popover with Provider, Model, and Reasoning (strictly the efforts supported by the chosen model).
 */
export function ModelEffortPopover({
  provider,
  providers,
  model,
  effort,
  pendingNext = null,
  disabled = false,
  open: controlledOpen,
  onOpenChange,
  onChange,
}: ModelEffortPopoverProps) {
  const [uncontrolledOpen, setUncontrolledOpen] = useState(false)
  const isOpen = controlledOpen !== undefined ? controlledOpen : uncontrolledOpen
  const [draft, setDraft] = useState<DraftSelection>(() =>
    buildInitialDraft(
      pendingNext?.provider ?? provider,
      pendingNext ? pendingNext.model : model,
      pendingNext ? pendingNext.effort : effort,
      providers,
    ),
  )
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  const setOpen = (next: boolean) => {
    if (next) {
      setDraft(
        buildInitialDraft(
          pendingNext?.provider ?? provider,
          pendingNext ? pendingNext.model : model,
          pendingNext ? pendingNext.effort : effort,
          providers,
        ),
      )
    }

    if (controlledOpen === undefined) {
      setUncontrolledOpen(next)
    }

    onOpenChange?.(next)
  }

  // Sync draft whenever controlled open transitions to true.
  const prevControlledOpenRef = useRef(controlledOpen)

  useEffect(() => {
    if (controlledOpen && !prevControlledOpenRef.current) {
      setDraft(
        buildInitialDraft(
          pendingNext?.provider ?? provider,
          pendingNext ? pendingNext.model : model,
          pendingNext ? pendingNext.effort : effort,
          providers,
        ),
      )
    }

    prevControlledOpenRef.current = controlledOpen
  }, [controlledOpen, pendingNext, provider, model, effort, providers])

  const activeProviderStatus = useMemo(
    () => providers.find((p) => p.kind === provider),
    [providers, provider],
  )
  const activeVisibleModels = useMemo(
    () => filterVisibleModels(activeProviderStatus?.models ?? [], activeProviderStatus?.kind),
    [activeProviderStatus?.models, activeProviderStatus?.kind],
  )
  const activeModelObj = useMemo(() => {
    const trimmed = model?.trim() ?? ''

    if (trimmed) {
      const exact = activeVisibleModels.find(
        (m) => m.id === trimmed || m.id.toLowerCase() === trimmed.toLowerCase(),
      )

      if (exact) {
        return exact
      }
    }

    return defaultModelFor(activeVisibleModels)
  }, [activeVisibleModels, model])

  const activeSupportedEfforts = supportedEffortsFor(activeModelObj)
  const activeEffortId = useMemo(() => {
    const trimmed = effort?.trim() ?? ''

    if (activeSupportedEfforts.length === 0) {
      return activeModelObj ? '' : trimmed
    }

    if (trimmed && activeSupportedEfforts.includes(trimmed)) {
      return trimmed
    }

    if (activeModelObj?.defaultEffort && activeSupportedEfforts.includes(activeModelObj.defaultEffort)) {
      return activeModelObj.defaultEffort
    }

    return ''
  }, [effort, activeSupportedEfforts, activeModelObj])

  const modelDisplayName = resolveShortModelLabel(provider, model, providers)
  const effortDisplay = activeEffortId ? effortLabel(activeEffortId) : null
  const pendingNextLabel = pendingNext ? formatPendingAgentLabel(pendingNext, provider, providers) : null

  const selectableProviders = useMemo(() => {
    const list = providers.filter((p) => p.installed || p.kind === provider || p.kind === pendingNext?.provider)

    if (list.length > 0) {
      return list
    }

    return providers
  }, [providers, provider, pendingNext?.provider])

  const draftProviderStatus = useMemo(
    () => providers.find((p) => p.kind === draft.provider),
    [providers, draft.provider],
  )
  const draftVisibleModels = useMemo(
    () => filterVisibleModels(draftProviderStatus?.models ?? [], draftProviderStatus?.kind),
    [draftProviderStatus?.models, draftProviderStatus?.kind],
  )
  const draftModelObj = useMemo(() => {
    const trimmed = draft.model.trim()

    if (trimmed) {
      const exact = draftVisibleModels.find(
        (m) => m.id === trimmed || m.id.toLowerCase() === trimmed.toLowerCase(),
      )

      if (exact) {
        return exact
      }
    }

    return defaultModelFor(draftVisibleModels)
  }, [draftVisibleModels, draft.model])

  const draftEffortOptions = useMemo(() => supportedEffortsFor(draftModelObj), [draftModelObj])

  useEffect(() => {
    if (!isOpen) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  })

  const handleSelectProvider = (nextProvider: ProviderKind) => {
    const status = providers.find((item) => item.kind === nextProvider)
    const visible = filterVisibleModels(status?.models ?? [], status?.kind)
    const nextModel = defaultModelFor(visible)
    setDraft({
      provider: nextProvider,
      model: nextModel?.id ?? '',
      effort: resolveEffortForModel(nextModel, draft.effort),
    })
  }

  const handleSelectModel = (nextModel: ProviderModel) => {
    setDraft((prev) => ({
      provider: prev.provider,
      model: nextModel.id,
      effort: resolveEffortForModel(nextModel, prev.effort),
    }))
  }

  const handleSelectEffort = (nextEffort: string) => {
    setDraft((prev) => ({
      ...prev,
      effort: nextEffort,
    }))
  }

  const handleApply = () => {
    const resolvedEffort = draftEffortOptions.includes(draft.effort) ? draft.effort : ''
    onChange({
      provider: draft.provider,
      model: draft.model.trim(),
      effort: resolvedEffort,
    })
    setOpen(false)
    triggerRef.current?.focus()
  }

  const triggerAriaLabel = effortDisplay
    ? `Model ${modelDisplayName}, effort ${effortDisplay}`
    : `Model ${modelDisplayName}`

  return (
    <div ref={containerRef} className="relative inline-flex max-w-full flex-wrap items-center gap-1">
      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        aria-haspopup="dialog"
        aria-expanded={isOpen}
        aria-label={triggerAriaLabel}
        title={`${terminalProviderLabel(provider)} · ${modelDisplayName}${effortDisplay ? ` · ${effortDisplay}` : ''}`}
        onClick={() => {
          if (!disabled) {
            setOpen(!isOpen)
          }
        }}
        className={`inline-flex h-7 max-w-full cursor-pointer items-center gap-1.5 rounded-md px-2 text-meta transition-colors duration-150 hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50 ${
          isOpen ? 'bg-muted text-foreground' : 'text-foreground'
        }`}
      >
        <AgentIcon provider={provider} name={providers.find((p) => p.kind === provider)?.displayName} className="size-3.5 shrink-0" />
        <span className="truncate font-medium text-foreground">{modelDisplayName}</span>
        {effortDisplay && (
          <>
            <span aria-hidden="true" className="text-muted-foreground">·</span>
            <span className="shrink-0 text-muted-foreground">{effortDisplay}</span>
          </>
        )}
      </button>

      {pendingNextLabel && (
        <span
          data-testid="pending-lead-badge"
          title={`Next turn uses ${pendingNextLabel}`}
          className="inline-flex h-6 max-w-full items-center gap-1 rounded-pill border border-border bg-card px-2 text-meta text-muted-foreground"
        >
          <Clock aria-hidden="true" className="size-3 shrink-0 text-primary" />
          <span className="truncate">Next: {pendingNextLabel}</span>
        </span>
      )}

      {isOpen && (
        <div
          role="dialog"
          aria-label="Model and reasoning"
          className="absolute bottom-full left-0 z-40 mb-2 flex w-[312px] max-w-[calc(100vw-24px)] flex-col gap-3 rounded-2xl border border-border bg-card p-3.5 shadow-card-drag"
        >
          {/* Provider selector */}
          <div className="flex flex-col gap-1.5">
            <span className="text-meta font-semibold text-muted-foreground">Provider</span>
            <div role="radiogroup" aria-label="Provider" className="flex flex-wrap gap-1.5">
              {selectableProviders.map((prov) => {
                const ready = isProviderReady(prov)
                const isSelected = draft.provider === prov.kind
                const provDisabled = !ready && prov.kind !== provider && prov.kind !== pendingNext?.provider
                return (
                  <button
                    key={prov.kind}
                    type="button"
                    role="radio"
                    aria-checked={isSelected}
                    disabled={provDisabled}
                    title={provDisabled ? `${prov.displayName} is not signed in` : prov.displayName}
                    onClick={() => handleSelectProvider(prov.kind)}
                    className={`inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-md border px-2.5 text-meta font-medium transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-50 ${
                      isSelected
                        ? 'border-primary bg-primary/10 text-foreground'
                        : 'border-border bg-surface text-muted-foreground hover:bg-muted hover:text-foreground'
                    }`}
                  >
                    <AgentIcon provider={prov.kind} name={prov.displayName} className="size-3.5 shrink-0" />
                    <span>{prov.displayName}</span>
                  </button>
                )
              })}
            </div>
          </div>

          {/* Model selector */}
          <div className="flex flex-col gap-1.5">
            <span className="text-meta font-semibold text-muted-foreground">Model</span>
            <div
              role="radiogroup"
              aria-label="Model"
              className="flex max-h-[180px] flex-col gap-0.5 overflow-y-auto"
            >
              {draftVisibleModels.length > 0 ? (
                draftVisibleModels.map((item) => {
                  const isSelected = draftModelObj?.id === item.id
                  const shortName = formatShortModel(item.displayName) ?? item.displayName
                  return (
                    <button
                      key={item.id}
                      type="button"
                      role="radio"
                      aria-checked={isSelected}
                      onClick={() => handleSelectModel(item)}
                      className={`flex w-full cursor-pointer items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-left transition-colors duration-150 hover:bg-muted ${
                        isSelected ? 'bg-muted text-foreground' : 'text-foreground'
                      }`}
                    >
                      <span className="flex min-w-0 flex-col">
                        <span className="truncate text-ui font-medium">{shortName}</span>
                        {item.description && (
                          <span className="truncate text-meta text-muted-foreground">{item.description}</span>
                        )}
                      </span>
                      {isSelected && <Check aria-hidden="true" className="size-3.5 shrink-0 text-primary" />}
                    </button>
                  )
                })
              ) : (
                <p className="px-1 py-1 text-meta text-muted-foreground">
                  Default model ({terminalProviderLabel(draft.provider)})
                </p>
              )}
            </div>
            <ModelNotice text={draftProviderStatus?.modelNotice} />
          </div>

          {/* Reasoning selector — only efforts supported by the chosen model */}
          {draftEffortOptions.length > 0 && (
            <div className="flex flex-col gap-1.5">
              <span className="text-meta font-semibold text-muted-foreground">Reasoning</span>
              <div role="radiogroup" aria-label="Reasoning" className="flex flex-wrap gap-1.5">
                {draftEffortOptions.map((item) => {
                  const isSelected = draft.effort === item
                  return (
                    <button
                      key={item}
                      type="button"
                      role="radio"
                      aria-checked={isSelected}
                      onClick={() => handleSelectEffort(item)}
                      className={`inline-flex h-7 cursor-pointer items-center gap-1 rounded-md border px-2.5 text-meta font-medium transition-colors duration-150 ${
                        isSelected
                          ? 'border-primary bg-primary/10 text-foreground'
                          : 'border-border bg-surface text-muted-foreground hover:bg-muted hover:text-foreground'
                      }`}
                    >
                      <span>{effortLabel(item)}</span>
                    </button>
                  )
                })}
              </div>
            </div>
          )}

          {/* Apply / Cancel footer */}
          <div className="flex items-center justify-end gap-2 border-t border-border pt-2.5">
            <button
              type="button"
              onClick={() => {
                setOpen(false)
                triggerRef.current?.focus()
              }}
              className="inline-flex h-7 cursor-pointer items-center rounded-md px-2.5 text-meta font-medium text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              Cancel
            </button>
            <button
              type="button"
              onClick={handleApply}
              className="inline-flex h-7 cursor-pointer items-center rounded-md bg-primary px-3 text-meta font-medium text-primary-foreground transition-opacity duration-150 hover:opacity-90"
            >
              Apply
            </button>
          </div>
        </div>
      )}
    </div>
  )
}
