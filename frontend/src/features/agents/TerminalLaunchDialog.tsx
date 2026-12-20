import { useEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { Loader2, Terminal, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { apiErrorMessage } from '../../lib/api'
import { isProviderReady, listProviders, refreshProvider, type ProviderKind, type ProviderStatus } from '../../lib/providers'
import type { StartTerminalRequest, TerminalDescriptor, TerminalPermissionMode } from '../../lib/terminals'
import { DEFAULT_CHOICE, ModelEffortPicker, type ModelChoice } from '../providers/ModelEffortPicker'

type TerminalProvider = 'claudeCode' | 'codex'

interface PermissionOption {
  value: TerminalPermissionMode
  label: string
  hint: string
}

const CLAUDE_PERMISSION_MODES: readonly PermissionOption[] = [
  { value: 'default', label: 'Default', hint: 'Claude prompts before file edits and shell commands.' },
  { value: 'acceptEdits', label: 'Accept edits', hint: 'Auto-accepts file edits; prompts before shell commands.' },
  { value: 'bypassPermissions', label: 'Bypass permissions', hint: 'Runs tools without permission prompts.' },
]

const CODEX_PERMISSION_MODES: readonly PermissionOption[] = [
  { value: 'default', label: 'Default', hint: 'Codex uses its standard approval and sandbox prompts.' },
  { value: 'fullAccess', label: 'Full access', hint: 'Bypasses Codex approvals and sandbox.' },
]

export function permissionModesForProvider(provider: TerminalProvider): readonly PermissionOption[] {
  return provider === 'codex' ? CODEX_PERMISSION_MODES : CLAUDE_PERMISSION_MODES
}

function launchPermissions(provider: TerminalProvider, includeReadOnly: boolean): readonly PermissionOption[] {
  if (!includeReadOnly) {
    return permissionModesForProvider(provider)
  }

  return [
    ...permissionModesForProvider(provider),
    { value: 'readOnly', label: 'Read only', hint: 'Inspect the workspace without taking its writer lease.' },
  ]
}

export interface TerminalLaunchDialogProps {
  open: boolean
  ticketKey: string
  defaultProvider?: ProviderKind | null
  previous?: Pick<TerminalDescriptor, 'provider' | 'model' | 'effort' | 'permissionMode' | 'role'> | null
  onCancel: () => void
  onLaunch: (request: StartTerminalRequest) => Promise<void>
}

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

function isTerminalProvider(kind: ProviderKind | null | undefined): kind is TerminalProvider {
  return kind === 'claudeCode' || kind === 'codex'
}

/**
 * Launch modal for opening an interactive CLI terminal on a ticket (D33).
 * Uses `ModelEffortPicker` plus provider-specific CLI permission mode choices.
 */
export function TerminalLaunchDialog({
  open,
  ticketKey,
  defaultProvider = null,
  previous,
  onCancel,
  onLaunch,
}: TerminalLaunchDialogProps) {
  const [providers, setProviders] = useState<ProviderStatus[]>([])
  const [loaded, setLoaded] = useState(false)
  const [provider, setProvider] = useState<TerminalProvider>(isTerminalProvider(defaultProvider) ? defaultProvider : 'claudeCode')
  const [choice, setChoice] = useState<ModelChoice>(DEFAULT_CHOICE)
  const [permissionMode, setPermissionMode] = useState<TerminalPermissionMode>('default')
  const [refreshingModels, setRefreshingModels] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const dialogRef = useRef<HTMLElement>(null)
  const onCancelRef = useRef(onCancel)
  const busyRef = useRef(busy)

  useEffect(() => {
    onCancelRef.current = onCancel
    busyRef.current = busy
  }, [onCancel, busy])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    let active = true

    listProviders()
      .then((list) => {
        if (!active) {
          return
        }

        const supported = (Array.isArray(list) ? list : []).filter((p) => isTerminalProvider(p.kind))
        setProviders(supported)
        setLoaded(true)

        const ready = supported.filter(isProviderReady)
        const requested = previous?.provider ?? defaultProvider
        const preferred =
          isTerminalProvider(requested) && ready.some((p) => p.kind === requested)
            ? requested
            : (ready[0]?.kind as TerminalProvider | undefined) ??
              (isTerminalProvider(defaultProvider) ? defaultProvider : 'claudeCode')

        setProvider(preferred)
        const prior = previous?.provider === preferred ? previous : null
        const models = ready.find((p) => p.kind === preferred)?.models ?? []
        const model = models.find((m) => m.id === prior?.model)
        const effort = prior?.effort ?? ''
        const available = model ?? models.find((m) => m.isDefault)
        setChoice({ model: model?.id ?? '', effort: available?.efforts?.includes(effort) ? effort : '' })
        const permissions = launchPermissions(preferred, prior?.permissionMode === 'readOnly')
        setPermissionMode(permissions.find((mode) => mode.value === prior?.permissionMode)?.value ?? 'default')
        setError(null)
      })
      .catch(() => {
        if (active) {
          setProviders([])
          setLoaded(true)
        }
      })

    return () => {
      active = false
    }
  }, [open, defaultProvider, previous])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    dialogRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        if (!busyRef.current) {
          e.preventDefault()
          onCancelRef.current()
        }

        return
      }

      if (e.key !== 'Tab') {
        return
      }

      const container = dialogRef.current

      if (!container) {
        return
      }

      const focusable = Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR))

      if (focusable.length === 0) {
        e.preventDefault()
        container.focus()
        return
      }

      const first = focusable[0]!
      const last = focusable[focusable.length - 1]!
      const activeEl = document.activeElement instanceof HTMLElement ? document.activeElement : null
      const inside = activeEl !== null && container.contains(activeEl)

      if (e.shiftKey) {
        if (!inside || activeEl === first) {
          e.preventDefault()
          last.focus()
        }
      } else if (!inside || activeEl === last) {
        e.preventDefault()
        first.focus()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previousFocus && previousFocus.isConnected) {
        previousFocus.focus()
      }
    }
  }, [open])

  const providerOptions = useMemo(() => {
    const ready = providers.filter(isProviderReady)

    if (ready.length > 0) {
      return ready
    }

    if (providers.length > 0) {
      return providers
    }

    return [
      { kind: 'claudeCode' as const, displayName: 'Claude Code', models: [] },
      { kind: 'codex' as const, displayName: 'Codex', models: [] },
    ]
  }, [providers])

  if (!open) {
    return null
  }

  const activeProvider = providerOptions.find((p) => p.kind === provider) ?? providerOptions[0]
  const activeModels = activeProvider && Array.isArray(activeProvider.models) ? activeProvider.models : []
  const permissionOptions = launchPermissions(provider, previous?.permissionMode === 'readOnly')

  const handleProviderChange = (next: TerminalProvider) => {
    setProvider(next)
    setChoice(DEFAULT_CHOICE)
    setPermissionMode('default')
  }

  const handleRefreshModels = async () => {
    if (refreshingModels || busy) {
      return
    }

    setRefreshingModels(true)

    try {
      const updated = await refreshProvider(provider)
      setProviders((prev) => {
        const exists = prev.some((p) => p.kind === updated.kind)
        return exists ? prev.map((p) => (p.kind === updated.kind ? updated : p)) : [...prev, updated]
      })
    } catch (err) {
      setError(apiErrorMessage(err, 'Could not refresh provider models.'))
    } finally {
      setRefreshingModels(false)
    }
  }

  const handleSubmit = async (e: FormEvent) => {
    e.preventDefault()

    if (busy) {
      return
    }

    setBusy(true)
    setError(null)

    try {
      await onLaunch({
        provider,
        model: choice.model || undefined,
        effort: choice.effort || undefined,
        permissionMode,
        role: permissionMode === 'readOnly' && previous?.role === 'review' ? 'review' : 'code',
      })
      onCancel()
    } catch (err) {
      setError(apiErrorMessage(err, 'Could not open the terminal.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby="launch-terminal-title"
        className="flex w-full max-w-md flex-col gap-4 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start gap-2.5">
          <Terminal aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
          <div className="flex flex-col gap-1">
            <h2 id="launch-terminal-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Open terminal for <span className="font-mono text-[16px]">{ticketKey}</span>
            </h2>
            <p className="text-[13px] text-muted-foreground">
              Starts the official interactive CLI in the ticket workspace. The CLI&apos;s own prompts apply here, and automated workflow steps wait until you close it or hand back.
            </p>
          </div>
        </div>

        <form onSubmit={(e) => void handleSubmit(e)} aria-label="Launch terminal" className="flex flex-col gap-3 text-[13px]">
          <label htmlFor="terminal-launch-provider" className="flex items-center justify-between gap-3">
            <span className="font-medium text-foreground">Provider</span>
            <select
              id="terminal-launch-provider"
              value={provider}
              disabled={busy}
              onChange={(e) => handleProviderChange(e.target.value as TerminalProvider)}
              className="h-9 min-w-44 rounded-input border border-input bg-surface px-3 text-[13px] text-foreground"
            >
              {providerOptions.map((p) => (
                <option key={p.kind} value={p.kind}>
                  {p.displayName}
                </option>
              ))}
            </select>
          </label>

          <div className="flex flex-wrap items-center justify-end gap-2">
            <ModelEffortPicker
              idPrefix="terminal-launch"
              providerKind={provider}
              models={activeModels}
              value={choice}
              disabled={busy}
              refreshing={refreshingModels}
              onRefresh={() => void handleRefreshModels()}
              onChange={setChoice}
            />
          </div>

          <fieldset className="flex flex-col gap-1.5">
            <legend className="mb-1 text-[13px] font-semibold text-muted-foreground">CLI permission mode</legend>
            {permissionOptions.map((opt) => (
              <label
                key={opt.value}
                className="flex cursor-pointer items-start gap-2 rounded-input border border-border bg-surface px-3 py-2 hover:bg-muted/60"
              >
                <input
                  type="radio"
                  name="terminal-permission-mode"
                  value={opt.value}
                  checked={permissionMode === opt.value}
                  disabled={busy}
                  onChange={() => setPermissionMode(opt.value)}
                  className="mt-1"
                />
                <span className="flex flex-col">
                  <span className="font-medium text-foreground">{opt.label}</span>
                  <span className="text-[12px] text-muted-foreground">{opt.hint}</span>
                </span>
              </label>
            ))}
          </fieldset>

          {loaded && providers.length > 0 && !providers.some(isProviderReady) && (
            <p className="text-[12px] text-warning">
              No ready provider detected yet. Check Settings → Providers if launch fails.
            </p>
          )}

          {error && (
            <p role="alert" className="flex items-center gap-1.5 text-[12px] text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{error}</span>
            </p>
          )}

          <div className="flex justify-end gap-2 pt-1">
            <Button variant="secondary" disabled={busy} onClick={onCancel}>
              Cancel
            </Button>
            <Button variant="primary" type="submit" disabled={busy}>
              {busy ? (
                <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              ) : (
                <Terminal aria-hidden="true" className="size-4" />
              )}
              Open terminal
            </Button>
          </div>
        </form>
      </section>
    </div>
  )
}
