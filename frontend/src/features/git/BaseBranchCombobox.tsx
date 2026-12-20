import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { Check, ChevronDown, GitBranch, Loader2, RefreshCw, RotateCcw } from 'lucide-react'
import { Button } from '../../components/Button'
import { FIELD_INPUT_CLASS } from '../../components/Field'
import type { BranchList } from '../../lib/git'

export interface BaseBranchComboboxProps {
  id?: string
  label?: string
  value: string
  recommendedBase?: string | null
  branches: BranchList | null
  disabled?: boolean
  fetching?: boolean
  error?: string | null
  placeholder?: string
  compact?: boolean
  onChange: (nextValue: string) => void
  onCommit?: (nextValue: string) => void
  onFetch?: () => Promise<void> | void
}

interface ComboboxOption {
  value: string
  group: 'recommended' | 'remote' | 'local'
  detail?: string
}

/**
 * Resolves the recommended base branch in priority order:
 * 1. Explicit project default (`projects.default_base_branch`)
 * 2. Backend-resolved `branches.defaultBase` (project default -> origin/HEAD -> main -> master)
 * 3. Client fallback (`origin/main` -> `main` -> `master` -> `origin/master` -> current branch)
 */
export function resolveRecommendedBase(branches: BranchList | null, preferredBase?: string | null): string | null {
  const preferred = preferredBase?.trim()

  if (preferred) {
    return preferred
  }

  const backendDefault = branches?.defaultBase?.trim()

  if (backendDefault) {
    return backendDefault
  }

  const remoteNames = new Set((branches?.remote ?? []).map((b) => b.name))
  const localNames = new Set((branches?.local ?? []).map((b) => b.name))

  if (remoteNames.has('origin/main')) {
    return 'origin/main'
  }

  if (localNames.has('main')) {
    return 'main'
  }

  if (localNames.has('master')) {
    return 'master'
  }

  if (remoteNames.has('origin/master')) {
    return 'origin/master'
  }

  if (branches?.current?.trim()) {
    return branches.current.trim()
  }

  return branches?.local?.[0]?.name ?? null
}

/**
 * Single searchable combobox for choosing a Git base branch (B11).
 * Carries the real selected value, opens grouped under Recommended / Remote / Local,
 * filters as the user types, supports inline Fetch branches, and offers a "Use recommended" reset.
 */
export function BaseBranchCombobox({
  id,
  label = 'Base branch',
  value,
  recommendedBase,
  branches,
  disabled = false,
  fetching = false,
  error = null,
  placeholder,
  compact = false,
  onChange,
  onCommit,
  onFetch,
}: BaseBranchComboboxProps) {
  const autoId = useId()
  const inputId = id ?? `${autoId}-input`
  const listboxId = `${inputId}-listbox`
  const containerRef = useRef<HTMLDivElement>(null)
  const [open, setOpen] = useState(false)
  const [filtering, setFiltering] = useState(false)
  const [activeIndex, setActiveIndex] = useState(0)

  const resolvedRecommended = useMemo(() => {
    const trimmed = recommendedBase?.trim()
    return trimmed && trimmed.length > 0 ? trimmed : resolveRecommendedBase(branches)
  }, [recommendedBase, branches])

  const normalizedValue = value.trim()
  const isRecommended = Boolean(resolvedRecommended && normalizedValue === resolvedRecommended)
  const canResetToRecommended = Boolean(resolvedRecommended && normalizedValue.length > 0 && normalizedValue !== resolvedRecommended)

  const allOptions = useMemo(() => {
    const list: ComboboxOption[] = []
    const seen = new Set<string>()

    if (resolvedRecommended) {
      seen.add(resolvedRecommended)
      list.push({ value: resolvedRecommended, group: 'recommended', detail: 'Recommended' })
    }

    for (const remote of branches?.remote ?? []) {
      if (remote.name && !seen.has(remote.name)) {
        seen.add(remote.name)
        list.push({ value: remote.name, group: 'remote', detail: remote.remote })
      }
    }

    for (const local of branches?.local ?? []) {
      if (local.name && !seen.has(local.name)) {
        seen.add(local.name)
        list.push({ value: local.name, group: 'local', detail: local.isCurrent ? 'current' : undefined })
      }
    }

    return list
  }, [branches, resolvedRecommended])

  const filteredOptions = useMemo(() => {
    if (!filtering) {
      return allOptions
    }

    const query = normalizedValue.toLowerCase()

    if (!query) {
      return allOptions
    }

    return allOptions.filter((option) => option.value.toLowerCase().includes(query))
  }, [allOptions, filtering, normalizedValue])

  const groups = useMemo(() => {
    const recommended = filteredOptions.filter((o) => o.group === 'recommended')
    const remote = filteredOptions.filter((o) => o.group === 'remote')
    const local = filteredOptions.filter((o) => o.group === 'local')
    const ordered: Array<{ id: ComboboxOption['group']; heading: string; items: ComboboxOption[] }> = []

    if (recommended.length > 0) {
      ordered.push({ id: 'recommended', heading: 'Recommended', items: recommended })
    }

    if (remote.length > 0) {
      ordered.push({ id: 'remote', heading: 'Remote', items: remote })
    }

    if (local.length > 0) {
      ordered.push({ id: 'local', heading: 'Local', items: local })
    }

    return ordered
  }, [filteredOptions])

  const flatOptions = useMemo(() => groups.flatMap((g) => g.items), [groups])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const handlePointerDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
        setFiltering(false)
      }
    }

    document.addEventListener('mousedown', handlePointerDown)
    return () => document.removeEventListener('mousedown', handlePointerDown)
  }, [open])

  const selectOption = (nextValue: string) => {
    onChange(nextValue)
    onCommit?.(nextValue)
    setOpen(false)
    setFiltering(false)
    setActiveIndex(0)
  }

  const handleKeyDown = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === 'Escape') {
      if (open) {
        event.preventDefault()
        setOpen(false)
        setFiltering(false)
      }

      return
    }

    if (event.key === 'ArrowDown') {
      event.preventDefault()

      if (!open) {
        setOpen(true)
        setActiveIndex(0)
        return
      }

      if (flatOptions.length > 0) {
        setActiveIndex((idx) => (idx + 1) % flatOptions.length)
      }

      return
    }

    if (event.key === 'ArrowUp') {
      event.preventDefault()

      if (!open) {
        setOpen(true)
        setActiveIndex(Math.max(0, flatOptions.length - 1))
        return
      }

      if (flatOptions.length > 0) {
        setActiveIndex((idx) => (idx - 1 + flatOptions.length) % flatOptions.length)
      }

      return
    }

    if (event.key === 'Enter') {
      if (open && flatOptions.length > 0) {
        const target = flatOptions[Math.min(activeIndex, flatOptions.length - 1)]

        if (target) {
          event.preventDefault()
          selectOption(target.value)
          return
        }
      }

      if (onCommit) {
        event.preventDefault()
        onCommit(value)
      }
    }
  }

  const heightClass = compact ? 'h-8 text-[12px]' : 'h-9 text-[12.5px]'

  return (
    <div ref={containerRef} className="flex flex-col gap-1.5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <label htmlFor={inputId} className="inline-flex items-center gap-1.5 text-[12px] font-medium text-muted-foreground">
          <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{label}</span>
        </label>
        <div className="flex items-center gap-2 text-[12px]">
          {isRecommended && (
            <span className="rounded-pill border border-border bg-muted px-2 py-0.5 text-[11.5px] font-medium text-foreground">
              Recommended
            </span>
          )}
          {canResetToRecommended && resolvedRecommended && (
            <button
              type="button"
              disabled={disabled || fetching}
              onClick={() => selectOption(resolvedRecommended)}
              className="inline-flex cursor-pointer items-center gap-1 text-[12px] text-link hover:underline disabled:cursor-not-allowed disabled:opacity-50"
            >
              <RotateCcw aria-hidden="true" className="size-3" />
              <span>Use recommended</span>
            </button>
          )}
        </div>
      </div>

      <div className="flex items-center gap-2">
        <div className="relative min-w-0 flex-1">
          <input
            id={inputId}
            type="text"
            role="combobox"
            aria-autocomplete="list"
            aria-expanded={open}
            aria-controls={open ? listboxId : undefined}
            spellCheck={false}
            autoComplete="off"
            value={value}
            disabled={disabled}
            placeholder={placeholder ?? (resolvedRecommended || 'Choose a base branch')}
            onFocus={() => {
              setOpen(true)
              setFiltering(false)
              setActiveIndex(0)
            }}
            onChange={(event) => {
              onChange(event.target.value)
              setOpen(true)
              setFiltering(true)
              setActiveIndex(0)
            }}
            onKeyDown={handleKeyDown}
            className={`${FIELD_INPUT_CLASS} ${heightClass} w-full pr-8 font-mono`}
          />
          <button
            type="button"
            tabIndex={-1}
            disabled={disabled}
            aria-label="Toggle base branch options"
            onClick={() => {
              setOpen((wasOpen) => {
                if (!wasOpen) {
                  setFiltering(false)
                  setActiveIndex(0)
                }

                return !wasOpen
              })
            }}
            className="absolute inset-y-0 right-0 flex w-8 cursor-pointer items-center justify-center text-muted-foreground hover:text-foreground disabled:cursor-not-allowed disabled:opacity-50"
          >
            <ChevronDown aria-hidden="true" className={`size-4 transition-transform duration-150 ${open ? 'rotate-180' : ''}`} />
          </button>

          {open && (
            <div
              id={listboxId}
              role="listbox"
              aria-label={`${label} options`}
              className="absolute left-0 right-0 top-[calc(100%+4px)] z-30 max-h-60 overflow-y-auto rounded-card border border-border bg-card p-1 shadow-card-drag"
            >
              {groups.length === 0 ? (
                <p className="px-2.5 py-2 text-[12px] text-muted-foreground">No matching branches. Press Enter or type any valid Git ref.</p>
              ) : (
                groups.map((group) => (
                  <div key={group.id} role="group" aria-label={group.heading} className="mb-1 last:mb-0">
                    <div className="px-2.5 py-1 text-[12px] font-semibold text-muted-foreground">{group.heading}</div>
                    {group.items.map((option) => {
                      const flatIdx = flatOptions.indexOf(option)
                      const isSelected = option.value === normalizedValue
                      const isActive = flatIdx === activeIndex
                      return (
                        <button
                          key={`${group.id}:${option.value}`}
                          type="button"
                          role="option"
                          aria-selected={isSelected}
                          onMouseDown={(event) => {
                            event.preventDefault()
                            selectOption(option.value)
                          }}
                          onMouseEnter={() => setActiveIndex(flatIdx)}
                          className={`flex w-full cursor-pointer items-center justify-between gap-2 rounded-[8px] px-2.5 py-1.5 text-left text-[12.5px] transition-colors duration-150 ${
                            isActive ? 'bg-muted text-foreground' : 'text-foreground hover:bg-muted/60'
                          }`}
                        >
                          <span className="flex min-w-0 items-center gap-1.5 font-mono">
                            <Check aria-hidden="true" className={`size-3.5 shrink-0 ${isSelected ? 'text-primary' : 'opacity-0'}`} />
                            <span className="truncate">{option.value}</span>
                          </span>
                          {option.group === 'recommended' ? (
                            <span className="shrink-0 rounded-pill border border-border bg-surface px-1.5 py-0.5 text-[11px] font-medium text-muted-foreground">
                              Recommended
                            </span>
                          ) : option.detail ? (
                            <span className="shrink-0 text-[11.5px] text-muted-foreground">{option.detail}</span>
                          ) : null}
                        </button>
                      )
                    })}
                  </div>
                ))
              )}
            </div>
          )}
        </div>

        {onFetch && (
          <Button
            variant="secondary"
            disabled={fetching || disabled}
            onClick={() => void onFetch()}
            className={compact ? 'h-8 shrink-0 px-2.5 text-[12px]' : 'h-9 shrink-0 px-3 text-[12.5px]'}
          >
            {fetching ? (
              <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
            ) : (
              <RefreshCw aria-hidden="true" className="size-3.5" />
            )}
            <span>{fetching ? 'Fetching…' : 'Fetch branches'}</span>
          </Button>
        )}
      </div>

      {error && (
        <p role="alert" className="text-[12px] text-danger">
          {error}
        </p>
      )}
    </div>
  )
}
