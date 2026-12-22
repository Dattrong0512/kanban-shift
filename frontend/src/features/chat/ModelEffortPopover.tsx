import { useEffect, useMemo, useRef, useState } from 'react'
import { Check, ChevronRight } from 'lucide-react'
import { formatShortModel } from '../agents/agentApi'
import { terminalProviderLabel } from '../agents/terminalApi'
import { effortLabel, filterVisibleModels } from '../providers/ModelEffortPicker'
import { isProviderReady, type ProviderKind, type ProviderModel, type ProviderStatus } from '../providers/providerApi'

export interface ModelEffortPopoverProps {
  provider: ProviderKind
  providers: readonly ProviderStatus[]
  model: string | null
  effort: string | null
  disabled?: boolean
  onChange: (next: { provider: ProviderKind; model: string; effort: string }) => void
}

type ExpandedSection = 'none' | 'effort' | 'models'

const FALLBACK_EFFORTS = ['low', 'medium', 'high'] as const

function describeModel(model: ProviderModel | undefined, provider: ProviderKind): string {
  if (model?.description && model.description.trim().length > 0) {
    return model.description.trim()
  }

  const lower = (model?.id ?? model?.displayName ?? '').toLowerCase()

  if (lower.includes('opus')) {
    return 'For complex work and everyday tasks'
  }

  if (lower.includes('sonnet')) {
    return 'Balanced speed and coding accuracy'
  }

  if (lower.includes('haiku') || lower.includes('mini') || lower.includes('flash')) {
    return 'Fast responses for lightweight tasks'
  }

  if (provider === 'codex') {
    return 'Code-focused reasoning and workspace edits'
  }

  return 'Default model for this workspace'
}

function tierBadgeFor(providerStatus: ProviderStatus | undefined, provider: ProviderKind): string | null {
  const plan = providerStatus?.auth?.plan?.trim()

  if (plan) {
    return plan.charAt(0).toUpperCase() + plan.slice(1).toLowerCase()
  }

  if (provider === 'claudeCode') {
    return 'Claude'
  }

  if (provider === 'codex') {
    return 'Codex'
  }

  if (provider === 'geminiCli') {
    return 'Gemini'
  }

  return null
}

/**
 * Claude-Desktop-inspired inline Model + Effort selector popover (`Opus 5.5  Medium`).
 * Displays active model with badge/description/checkmark, expandable Effort row, and expandable More models row.
 */
export function ModelEffortPopover({
  provider,
  providers,
  model,
  effort,
  disabled = false,
  onChange,
}: ModelEffortPopoverProps) {
  const [open, setOpen] = useState(false)
  const [section, setSection] = useState<ExpandedSection>('none')
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  const activeProviderStatus = useMemo(
    () => providers.find((p) => p.kind === provider),
    [providers, provider],
  )

  const visibleModels = useMemo(
    () => filterVisibleModels(activeProviderStatus?.models ?? []),
    [activeProviderStatus?.models],
  )

  const exactModelObj = useMemo(() => {
    const trimmed = model?.trim()

    if (!trimmed) {
      return null
    }

    return visibleModels.find((m) => m.id === trimmed || m.id.toLowerCase() === trimmed.toLowerCase()) ?? null
  }, [visibleModels, model])

  const activeModelObj = exactModelObj ?? visibleModels.find((m) => m.isDefault) ?? visibleModels[0]

  const effortOptions = useMemo(() => {
    if (activeModelObj?.efforts && activeModelObj.efforts.length > 0) {
      return activeModelObj.efforts
    }

    if (provider === 'geminiCli') {
      return []
    }

    return [...FALLBACK_EFFORTS]
  }, [activeModelObj, provider])

  const activeEffortId = useMemo(() => {
    const trimmed = effort?.trim()

    if (trimmed) {
      return trimmed
    }

    if (activeModelObj?.defaultEffort) {
      return activeModelObj.defaultEffort
    }

    return effortOptions.includes('medium') ? 'medium' : (effortOptions[0] ?? '')
  }, [effort, activeModelObj, effortOptions])

  const modelDisplayName =
    (exactModelObj ? (formatShortModel(exactModelObj.displayName) ?? exactModelObj.displayName) : null) ??
    formatShortModel(model) ??
    (activeModelObj ? (formatShortModel(activeModelObj.displayName) ?? activeModelObj.displayName) : null) ??
    terminalProviderLabel(provider)
  const effortDisplay = activeEffortId ? effortLabel(activeEffortId) : null
  const tierBadge = tierBadgeFor(activeProviderStatus, provider)

  const selectableProviders = useMemo(
    () => providers.filter((p) => p.installed || p.kind === provider),
    [providers, provider],
  )

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
        setSection('none')
      }
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        setOpen(false)
        setSection('none')
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [open])

  const handleToggleOpen = () => {
    if (disabled) {
      return
    }

    setOpen((prev) => {
      const next = !prev

      if (!next) {
        setSection('none')
      }

      return next
    })
  }

  const handlePickEffort = (nextEffort: string) => {
    const nextModelId = model?.trim() || activeModelObj?.id || ''
    onChange({
      provider,
      model: nextModelId,
      effort: nextEffort,
    })
    setOpen(false)
    setSection('none')
    triggerRef.current?.focus()
  }

  const handlePickModel = (targetProvider: ProviderKind, targetModel: ProviderModel) => {
    const supportedEfforts = targetModel.efforts ?? []
    const nextEffort =
      activeEffortId && supportedEfforts.includes(activeEffortId)
        ? activeEffortId
        : (targetModel.defaultEffort ?? supportedEfforts[0] ?? '')

    onChange({
      provider: targetProvider,
      model: targetModel.id,
      effort: nextEffort,
    })
    setOpen(false)
    setSection('none')
    triggerRef.current?.focus()
  }

  return (
    <div ref={containerRef} className="relative">
      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-label={effortDisplay ? `Model ${modelDisplayName}, effort ${effortDisplay}` : `Model ${modelDisplayName}`}
        onClick={handleToggleOpen}
        className={`inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-[8px] px-2 text-[12.5px] transition-colors duration-150 hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50 ${
          open ? 'bg-muted text-foreground' : 'text-foreground'
        }`}
      >
        <span className="font-medium text-foreground">{modelDisplayName}</span>
        {effortDisplay && <span className="text-muted-foreground">{effortDisplay}</span>}
      </button>

      {open && (
        <div
          role="dialog"
          aria-label="Model and effort"
          className="absolute bottom-full left-0 z-40 mb-2 w-[308px] max-w-[calc(100vw-24px)] overflow-hidden rounded-[16px] border border-border bg-card shadow-card-drag"
        >
          {/* Top active model summary row */}
          <div className="flex items-start justify-between gap-3 px-4 py-3">
            <div className="flex min-w-0 flex-col gap-0.5">
              <div className="flex items-center gap-2">
                <span className="truncate text-[14px] font-medium text-foreground">{modelDisplayName}</span>
                {tierBadge && (
                  <span className="inline-flex shrink-0 items-center rounded-[6px] bg-primary/12 px-1.5 py-0.5 text-[12px] font-medium text-primary">
                    {tierBadge}
                  </span>
                )}
              </div>
              <p className="text-[12.5px] text-muted-foreground">
                {describeModel(activeModelObj, provider)}
              </p>
            </div>
            <Check aria-hidden="true" className="mt-1 size-4 shrink-0 text-primary" />
          </div>

          <div className="border-t border-border" />

          {/* Effort expandable row */}
          {effortOptions.length > 0 && (
            <div className="p-1.5">
              <button
                type="button"
                aria-expanded={section === 'effort'}
                onClick={() => setSection((prev) => (prev === 'effort' ? 'none' : 'effort'))}
                className="flex w-full cursor-pointer items-center justify-between rounded-[10px] px-2.5 py-2 text-left text-[13.5px] text-foreground transition-colors duration-150 hover:bg-muted"
              >
                <span className="font-medium">Effort</span>
                <span className="inline-flex items-center gap-1 text-[13px] text-muted-foreground">
                  <span>{effortDisplay ?? 'Default'}</span>
                  <ChevronRight
                    aria-hidden="true"
                    className={`size-4 transition-transform duration-150 ${section === 'effort' ? 'rotate-90' : ''}`}
                  />
                </span>
              </button>

              {section === 'effort' && (
                <div role="radiogroup" aria-label="Reasoning effort" className="mt-1 flex flex-col gap-0.5 px-1 pb-1">
                  {effortOptions.map((item) => {
                    const selected = activeEffortId === item
                    return (
                      <button
                        key={item}
                        type="button"
                        role="radio"
                        aria-checked={selected}
                        onClick={() => handlePickEffort(item)}
                        className={`flex w-full cursor-pointer items-center justify-between rounded-[8px] px-2.5 py-1.5 text-left text-[13px] transition-colors duration-150 hover:bg-muted ${
                          selected ? 'bg-muted font-medium text-foreground' : 'text-muted-foreground hover:text-foreground'
                        }`}
                      >
                        <span>{effortLabel(item)}</span>
                        {selected && <Check aria-hidden="true" className="size-3.5 shrink-0 text-primary" />}
                      </button>
                    )
                  })}
                </div>
              )}
            </div>
          )}

          {/* More models expandable row */}
          <div className="border-t border-border p-1.5">
            <button
              type="button"
              aria-expanded={section === 'models'}
              onClick={() => setSection((prev) => (prev === 'models' ? 'none' : 'models'))}
              className="flex w-full cursor-pointer items-center justify-between rounded-[10px] px-2.5 py-2 text-left text-[13.5px] text-foreground transition-colors duration-150 hover:bg-muted"
            >
              <span className="font-medium">More models</span>
              <ChevronRight
                aria-hidden="true"
                className={`size-4 text-muted-foreground transition-transform duration-150 ${section === 'models' ? 'rotate-90' : ''}`}
              />
            </button>

            {section === 'models' && (
              <div className="mt-1 flex max-h-[220px] flex-col gap-1 overflow-y-auto px-1 pb-1">
                {selectableProviders.length > 0 ? (
                  selectableProviders.map((prov) => {
                    const provModels = filterVisibleModels(prov.models)
                    const ready = isProviderReady(prov)
                    const provDisabled = !ready && prov.kind !== provider

                    if (provModels.length === 0) {
                      if (prov.kind === provider || !ready) {
                        return null
                      }

                      return (
                        <div key={prov.kind} className="flex flex-col gap-0.5">
                          {selectableProviders.length > 1 && (
                            <p className="px-2 pt-1.5 pb-0.5 text-[12px] font-semibold text-muted-foreground">
                              {prov.displayName}
                            </p>
                          )}
                          <button
                            type="button"
                            onClick={() =>
                              handlePickModel(prov.kind, {
                                id: '',
                                displayName: `${prov.displayName} Default`,
                                isDefault: true,
                              })
                            }
                            className="flex w-full cursor-pointer items-center justify-between gap-2 rounded-[8px] px-2.5 py-1.5 text-left text-foreground transition-colors duration-150 hover:bg-muted"
                          >
                            <span className="truncate text-[13px] font-medium">Default model</span>
                          </button>
                        </div>
                      )
                    }

                    return (
                      <div key={prov.kind} className="flex flex-col gap-0.5">
                        {selectableProviders.length > 1 && (
                          <p className="flex items-center justify-between gap-2 px-2 pt-1.5 pb-0.5 text-[12px] font-semibold text-muted-foreground">
                            <span>{prov.displayName}</span>
                            {provDisabled && <span className="font-normal">Not signed in</span>}
                          </p>
                        )}
                        {provModels.map((item) => {
                          const isCurrent = prov.kind === provider && activeModelObj?.id === item.id
                          const shortName = formatShortModel(item.displayName) ?? item.displayName
                          return (
                            <button
                              key={`${prov.kind}:${item.id}`}
                              type="button"
                              disabled={provDisabled}
                              onClick={() => handlePickModel(prov.kind, item)}
                              className={`flex w-full cursor-pointer items-center justify-between gap-2 rounded-[8px] px-2.5 py-1.5 text-left transition-colors duration-150 hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50 ${
                                isCurrent ? 'bg-muted text-foreground' : 'text-foreground'
                              }`}
                            >
                              <span className="flex min-w-0 flex-col">
                                <span className="truncate text-[13px] font-medium">{shortName}</span>
                                {item.description && (
                                  <span className="truncate text-[12px] text-muted-foreground">{item.description}</span>
                                )}
                              </span>
                              {isCurrent && <Check aria-hidden="true" className="size-3.5 shrink-0 text-primary" />}
                            </button>
                          )
                        })}
                      </div>
                    )
                  })
                ) : (
                  <p className="px-2.5 py-2 text-[12.5px] text-muted-foreground">
                    No additional models reported by {terminalProviderLabel(provider)}.
                  </p>
                )}
              </div>
            )}
          </div>
        </div>
      )}
    </div>
  )
}
