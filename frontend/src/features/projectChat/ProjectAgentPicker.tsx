import { useEffect, useMemo, useRef, useState } from 'react'
import { AlertTriangle, Check } from 'lucide-react'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { formatShortModel } from '../agents/agentApi'
import { terminalProviderLabel } from '../agents/terminalApi'
import { effortLabel, filterVisibleModels, findCatalogModel } from '../providers/ModelEffortPicker'
import { isProviderReady, type ProviderKind, type ProviderModel, type ProviderStatus } from '../providers/providerApi'
import { resolveShortModelLabel } from '../chat/providerDisplay'
import { readReportedContextWindow } from './projectChatApi'
import { evaluateModelAvailability, formatContextTokens } from './projectChatState'

export interface ProjectAgentSelection {
  provider: ProviderKind
  model: string | null
  effort: string | null
}

export interface ProjectAgentPickerProps {
  provider: ProviderKind
  providers: readonly ProviderStatus[]
  model: string | null
  effort: string | null
  disabled?: boolean
  open?: boolean
  onOpenChange?: (open: boolean) => void
  onChange: (next: ProjectAgentSelection) => void
  onRestoreFocus?: () => void
}

function defaultModelFor(models: readonly ProviderModel[]): ProviderModel | undefined {
  return models.find((item) => item.isDefault) ?? models[0]
}

function resolveEffort(model: ProviderModel | undefined, preferred: string | null): string | null {
  const efforts = model?.efforts ?? []

  if (efforts.length === 0) {
    return null
  }

  if (preferred && efforts.includes(preferred)) {
    return preferred
  }

  if (model?.defaultEffort && efforts.includes(model.defaultEffort)) {
    return model.defaultEffort
  }

  return efforts[0] ?? null
}

/**
 * Inline agent + model + effort picker menu.
 * Displays CLI-reported context sizes ONLY when present (never fabricated defaults).
 * Preserves missing saved models without auto-downgrading until the user chooses again (CLI-02).
 */
export function ProjectAgentPicker({
  provider,
  providers,
  model,
  effort,
  disabled = false,
  open: controlledOpen,
  onOpenChange,
  onChange,
  onRestoreFocus,
}: ProjectAgentPickerProps) {
  const [internalOpen, setInternalOpen] = useState(false)
  const isOpen = controlledOpen !== undefined ? controlledOpen : internalOpen
  const [draft, setDraft] = useState<ProjectAgentSelection>({ provider, model, effort })
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  const availability = useMemo(
    () => evaluateModelAvailability(provider, model, providers),
    [provider, model, providers],
  )

  const setOpen = (next: boolean) => {
    if (next) {
      setDraft({ provider, model, effort })
    }

    if (controlledOpen === undefined) {
      setInternalOpen(next)
    }

    onOpenChange?.(next)
  }

  useEffect(() => {
    if (!isOpen) {
      return undefined
    }

    const handleMouseDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        setOpen(false)
        if (onRestoreFocus) {
          onRestoreFocus()
        } else {
          triggerRef.current?.focus()
        }
      }
    }

    document.addEventListener('mousedown', handleMouseDown)
    document.addEventListener('keydown', handleKeyDown)
    return () => {
      document.removeEventListener('mousedown', handleMouseDown)
      document.removeEventListener('keydown', handleKeyDown)
    }
  })

  const draftStatus = useMemo(
    () => providers.find((item) => item.kind === draft.provider),
    [providers, draft.provider],
  )
  const draftVisibleModels = useMemo(
    () => filterVisibleModels(draftStatus?.models ?? [], draftStatus?.kind),
    [draftStatus],
  )
  const draftMatchedModel = useMemo(
    () => findCatalogModel(draftVisibleModels, draft.model),
    [draftVisibleModels, draft.model],
  )
  const draftMissingModel = Boolean(draft.model && draftVisibleModels.length > 0 && !draftMatchedModel)
  const draftEfforts = draftMatchedModel?.efforts ?? []

  const selectableProviders = useMemo(() => {
    const ready = providers.filter((item) => item.installed || item.kind === provider)
    return ready.length > 0 ? ready : providers
  }, [providers, provider])

  const activeLabel = availability.missing
    ? model ?? terminalProviderLabel(provider)
    : resolveShortModelLabel(provider, model, providers)
  const activeEffortText =
    !availability.missing && effort && availability.resolvedEfforts.includes(effort)
      ? effortLabel(effort)
      : null

  const handleSelectProvider = (nextProvider: ProviderKind) => {
    const nextStatus = providers.find((item) => item.kind === nextProvider)
    const visible = filterVisibleModels(nextStatus?.models ?? [], nextStatus?.kind)
    const first = defaultModelFor(visible)
    setDraft({
      provider: nextProvider,
      model: first?.id ?? null,
      effort: resolveEffort(first, draft.effort),
    })
  }

  const handleSelectModel = (nextModel: ProviderModel) => {
    setDraft({
      provider: draft.provider,
      model: nextModel.id,
      effort: resolveEffort(nextModel, draft.effort),
    })
  }

  const handleApply = () => {
    onChange({
      provider: draft.provider,
      model: draft.model,
      effort: draftMatchedModel ? resolveEffort(draftMatchedModel, draft.effort) : draft.effort,
    })
    setOpen(false)
    onRestoreFocus?.()
  }

  return (
    <div ref={containerRef} className="relative inline-flex items-center">
      <button
        ref={triggerRef}
        type="button"
        data-testid="project-agent-trigger"
        disabled={disabled}
        aria-haspopup="dialog"
        aria-expanded={isOpen}
        aria-label={activeEffortText ? `Agent ${activeLabel}, effort ${activeEffortText}` : `Agent ${activeLabel}`}
        onClick={() => setOpen(!isOpen)}
        className={`inline-flex h-7 max-w-full cursor-pointer items-center gap-1.5 rounded-md px-2 text-meta transition-colors duration-150 hover:bg-shell-hover disabled:cursor-not-allowed disabled:opacity-50 ${
          isOpen ? 'bg-shell-hover text-foreground' : 'text-foreground'
        }`}
      >
        <AgentIcon
          provider={provider}
          name={providers.find((item) => item.kind === provider)?.displayName}
          className="size-3.5 shrink-0"
        />
        <span className="truncate font-medium">{activeLabel}</span>
        {activeEffortText && (
          <>
            <span aria-hidden="true" className="text-muted-foreground">·</span>
            <span className="shrink-0 text-muted-foreground">{activeEffortText}</span>
          </>
        )}
        {availability.missing && (
          <AlertTriangle aria-hidden="true" className="size-3 shrink-0 text-warning" />
        )}
      </button>

      {isOpen && (
        <div
          role="dialog"
          aria-label="Agent and model"
          className="project-chat-popover flex w-[320px] max-w-[calc(100vw-24px)] flex-col gap-3 p-3"
        >
          <div className="flex flex-col gap-1.5">
            <span className="text-meta font-semibold text-muted-foreground">Agent</span>
            <div role="radiogroup" aria-label="Agent" className="flex flex-wrap gap-1.5">
              {selectableProviders.map((prov) => {
                const selected = draft.provider === prov.kind
                const ready = isProviderReady(prov)
                const provDisabled = !ready && prov.kind !== provider
                return (
                  <button
                    key={prov.kind}
                    type="button"
                    role="radio"
                    aria-checked={selected}
                    disabled={provDisabled}
                    onClick={() => handleSelectProvider(prov.kind)}
                    className={`inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-md border px-2 text-meta font-medium transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-50 ${
                      selected
                        ? 'border-primary bg-shell-active text-shell-active-fg'
                        : 'border-shell-divider bg-surface text-muted-foreground hover:bg-shell-hover hover:text-foreground'
                    }`}
                  >
                    <AgentIcon provider={prov.kind} name={prov.displayName} className="size-3.5 shrink-0" />
                    <span>{prov.displayName}</span>
                  </button>
                )
              })}
            </div>
          </div>

          <div className="flex flex-col gap-1.5">
            <span className="text-meta font-semibold text-muted-foreground">Model</span>
            {draftMissingModel && (
              <div role="status" className="flex items-start gap-1.5 rounded-md border border-warning/40 bg-tint-amber px-2 py-1.5 text-meta text-foreground">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
                <span>Saved model {draft.model} is no longer available. Select an available model.</span>
              </div>
            )}
            <div role="radiogroup" aria-label="Model" className="flex max-h-[180px] flex-col gap-0.5 overflow-y-auto">
              {draftVisibleModels.length === 0 ? (
                <p className="px-2 py-1.5 text-meta text-muted-foreground">
                  No model list reported by {terminalProviderLabel(draft.provider)}.
                </p>
              ) : (
                draftVisibleModels.map((item) => {
                  const selected = draftMatchedModel?.id === item.id
                  const label = formatShortModel(item.displayName) ?? item.displayName
                  const contextLabel = formatContextTokens(readReportedContextWindow(item))
                  return (
                    <button
                      key={item.id}
                      type="button"
                      role="radio"
                      aria-checked={selected}
                      onClick={() => handleSelectModel(item)}
                      className={`flex w-full cursor-pointer items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-left transition-colors duration-150 hover:bg-shell-hover ${
                        selected ? 'bg-shell-active text-shell-active-fg' : 'text-foreground'
                      }`}
                    >
                      <span className="flex min-w-0 flex-col">
                        <span className="truncate text-ui font-medium">{label}</span>
                        {contextLabel && (
                          <span className="truncate text-meta text-muted-foreground">{contextLabel}</span>
                        )}
                      </span>
                      {selected && <Check aria-hidden="true" className="size-3.5 shrink-0 text-primary" />}
                    </button>
                  )
                })
              )}
            </div>
          </div>

          {draftEfforts.length > 0 && (
            <div className="flex flex-col gap-1.5">
              <span className="text-meta font-semibold text-muted-foreground">Effort</span>
              <div role="radiogroup" aria-label="Effort" className="flex flex-wrap gap-1.5">
                {draftEfforts.map((item) => {
                  const selected = draft.effort === item
                  return (
                    <button
                      key={item}
                      type="button"
                      role="radio"
                      aria-checked={selected}
                      onClick={() => setDraft((prev) => ({ ...prev, effort: item }))}
                      className={`inline-flex h-7 cursor-pointer items-center rounded-md border px-2.5 text-meta font-medium transition-colors duration-150 ${
                        selected
                          ? 'border-primary bg-shell-active text-shell-active-fg'
                          : 'border-shell-divider bg-surface text-muted-foreground hover:bg-shell-hover hover:text-foreground'
                      }`}
                    >
                      <span>{effortLabel(item)}</span>
                    </button>
                  )
                })}
              </div>
            </div>
          )}

          <div className="flex items-center justify-end gap-2 border-t border-shell-divider pt-2">
            <button
              type="button"
              onClick={() => {
                setOpen(false)
                onRestoreFocus?.()
              }}
              className="inline-flex h-7 cursor-pointer items-center rounded-md px-2.5 text-meta font-medium text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground"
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
