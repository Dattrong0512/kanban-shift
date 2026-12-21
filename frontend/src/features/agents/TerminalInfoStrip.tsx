import { useCallback, useEffect, useMemo, useRef, useState, type MouseEvent } from 'react'
import {
  AlertTriangle,
  BarChart3,
  Check,
  ChevronDown,
  Copy,
  Eraser,
  Eye,
  FolderGit2,
  GitBranch,
  Loader2,
  LogIn,
  MoreHorizontal,
  Palette,
  Plus,
  Radio,
  RotateCcw,
  Search,
  Shield,
  Square,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { formatShortModel, type AgentSummary } from './agentApi'
import { formatCompactTokens, formatUsd } from '../usage/usageApi'
import { listProviders, type ProviderKind, type ProviderModel, type ProviderQuota, type ProviderStatus } from '../providers/providerApi'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import {
  isTerminalActive,
  normalizeProviderKind,
  normalizeTerminalPermissionMode,
  terminalProviderLabel,
  type ResumeState,
  type TerminalDescriptor,
} from './terminalApi'
import { effortLabel, filterVisibleModels, formatModelOptionLabel } from '../providers/ModelEffortPicker'
import { TerminalElapsedClock } from './TerminalElapsedClock'
import { isAgentCurrentlyWorking } from './terminalTabStatus'
import { isProviderSignedInNow, useDockProviderChangedTick } from './useDockProviders'

const PROVIDER_CHANGED_EVENTS = ['ProviderChanged'] as const
const NARROW_STRIP_BREAKPOINT_PX = 1100
const COMPACT_STRIP_BREAKPOINT_PX = 640

export interface TerminalInfoStripProps {
  terminal: TerminalDescriptor
  active: boolean
  realtime?: Realtime | null
  branch?: string | null
  agentSummary?: AgentSummary | null
  providerStatus?: ProviderStatus | null
  colorsLimited?: boolean
  diagnosticNote?: string | null
  broadcastEnabled?: boolean
  broadcastGroupedCount?: number
  hidePrimaryAction?: boolean
  /** Optional width override for deterministic responsive tests. */
  forceNarrow?: boolean
  onSwitchModelEffort?: (terminal: TerminalDescriptor, next: { model: string; effort: string }) => Promise<void> | void
  onHandBack?: (terminalId: string) => void
  onResumeTerminal?: (terminal: TerminalDescriptor) => void
  onSignIn?: (provider: ProviderKind) => Promise<void> | void
  onOpenSearch?: () => void
  onClear?: () => void
  onToggleBroadcast?: () => void
  onNewSession?: (terminal: TerminalDescriptor) => void
  onStop?: (terminalId: string) => void
}

type StripMenuKind = 'model' | 'effort' | 'tokens' | 'details' | 'overflow' | null

function positiveFinite(value: number | null | undefined): number | null {
  return typeof value === 'number' && Number.isFinite(value) && value > 0 ? value : null
}

function nonNegativeFinite(value: number | null | undefined): number | null {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : null
}

function formatExactTokenCount(value: number): string {
  return Math.round(value).toLocaleString()
}

interface PendingSwitch {
  kind: 'model' | 'effort'
  model: string
  effort: string
  label: string
}

function compactPermissionText(terminal: TerminalDescriptor): string {
  const mode = normalizeTerminalPermissionMode(terminal.permissionMode)

  if (terminal.isReadOnly || mode === 'readOnly') {
    return 'Read-only'
  }

  if (mode === 'acceptEdits') {
    return 'Accept edits'
  }

  if (mode === 'fullAccess') {
    return 'Full access'
  }

  if (mode === 'bypassPermissions') {
    return 'Bypass permissions'
  }

  return 'Default'
}

function compactWorkspaceName(workspacePath: string | null): string | null {
  if (!workspacePath) {
    return null
  }

  const trimmed = workspacePath.replace(/[\\/]+$/, '')
  const parts = trimmed.split(/[\\/]/)
  return parts[parts.length - 1] || trimmed
}

function formatResetTime(ms: number | null): string | null {
  if (ms === null || !Number.isFinite(ms)) {
    return null
  }

  return new Date(ms).toLocaleString(undefined, {
    weekday: 'short',
    hour: '2-digit',
    minute: '2-digit',
  })
}

function formatQuotaTooltip(quota: ProviderQuota): string {
  if (quota.limited) {
    const reset = formatResetTime(quota.resetsAt)
    return reset ? `Usage limit reached · resets ${reset}` : 'Usage limit reached'
  }

  const parts = quota.windows.map((w) => {
    const pct = Math.max(0, Math.min(100, Math.round(w.usedPercent)))
    const reset = formatResetTime(w.resetsAt)
    return reset ? `${w.name} ${pct}% (resets ${reset})` : `${w.name} ${pct}%`
  })
  return parts.join(' · ')
}

function matchModel(models: readonly ProviderModel[], modelId: string | null | undefined): ProviderModel | undefined {
  if (models.length === 0) {
    return undefined
  }

  const trimmed = modelId?.trim()

  if (trimmed) {
    const exact = models.find((m) => m.id === trimmed || m.id.toLowerCase() === trimmed.toLowerCase())

    if (exact) {
      return exact
    }
  }

  return models.find((m) => m.isDefault) ?? models[0]
}

function eventReportsSignedIn(events: EventEnvelope[] | undefined, provider: ProviderKind): boolean {
  if (!events) {
    return false
  }

  for (const ev of events) {
    const payload = ev.payload as Record<string, unknown> | null | undefined

    if (!payload || typeof payload !== 'object') {
      continue
    }

    const rawKind = payload.provider ?? payload.kind
    const matchesProvider = rawKind === undefined || normalizeProviderKind(rawKind) === provider

    if (!matchesProvider) {
      continue
    }

    if (payload.signedIn === true || payload.authState === 'loggedIn' || payload.state === 'loggedIn') {
      return true
    }

    const authObj = payload.auth as Record<string, unknown> | null | undefined

    if (authObj && authObj.state === 'loggedIn') {
      return true
    }
  }

  return false
}

/**
 * Resolves the active resume state from the server descriptor, updating `signed_out` -> `ready`
 * automatically as soon as `ProviderChanged` reports the provider is signed in.
 */
export function useEffectiveResumeState(
  terminal: TerminalDescriptor,
  providerStatus: ProviderStatus | null | undefined,
  realtime: Realtime | null | undefined,
): ResumeState | null {
  const [signedInOverrideForId, setSignedInOverrideForId] = useState<string | null>(null)
  const providerChangedTick = useDockProviderChangedTick()

  const handleProviderChanged = useCallback(
    (events?: EventEnvelope[]) => {
      if (terminal.resume?.state !== 'signed_out') {
        return
      }

      if (eventReportsSignedIn(events, terminal.provider)) {
        setSignedInOverrideForId(terminal.terminalId)
        return
      }

      void listProviders()
        .then((list) => {
          const matched = Array.isArray(list) ? list.find((p) => p.kind === terminal.provider) : undefined

          if (isProviderSignedInNow(matched)) {
            setSignedInOverrideForId(terminal.terminalId)
          }
        })
        .catch(() => undefined)
    },
    [terminal.resume?.state, terminal.provider, terminal.terminalId],
  )

  useRealtimeEvents(
    terminal.resume?.state === 'signed_out' ? (realtime ?? null) : null,
    PROVIDER_CHANGED_EVENTS,
    null,
    handleProviderChanged,
  )

  const serverState = terminal.resume?.state ?? null

  if (serverState === 'signed_out') {
    if (
      signedInOverrideForId === terminal.terminalId ||
      (providerChangedTick > 0 && isProviderSignedInNow(providerStatus))
    ) {
      return 'ready'
    }

    return 'signed_out'
  }

  return serverState
}

/**
 * Sleek 28px bottom info strip replacing the cluttered top terminal header bar (Section 3.1).
 * `Provider · Model ▾ · Effort ▾ | Permission | ⎇ branch ⧉ | Context ▰▰▰▱ 53% | 5h 20% · 7d 8% | 47m | [Primary Action] | ⋯`
 * Below 1100px, secondary metadata folds into a compact `+N` popover so the strip never overflows or wraps.
 */
export function TerminalInfoStrip({
  terminal,
  active,
  realtime = null,
  branch = null,
  agentSummary = null,
  providerStatus = null,
  colorsLimited = false,
  diagnosticNote = null,
  broadcastEnabled = false,
  broadcastGroupedCount = 0,
  hidePrimaryAction = false,
  forceNarrow,
  onSwitchModelEffort,
  onHandBack,
  onResumeTerminal,
  onSignIn,
  onOpenSearch,
  onClear,
  onToggleBroadcast,
  onNewSession,
  onStop,
}: TerminalInfoStripProps) {
  const [openMenu, setOpenMenu] = useState<StripMenuKind>(null)
  const [showTokensInDetails, setShowTokensInDetails] = useState(false)
  const [copiedWorkspace, setCopiedWorkspace] = useState(false)
  const [pendingSwitch, setPendingSwitch] = useState<PendingSwitch | null>(null)
  const [switching, setSwitching] = useState(false)
  const [measuredWidth, setMeasuredWidth] = useState(0)

  const stripRef = useRef<HTMLDivElement>(null)
  const tokenTriggerRef = useRef<HTMLButtonElement>(null)
  const effectiveResumeState = useEffectiveResumeState(terminal, providerStatus, realtime)

  useEffect(() => {
    if (forceNarrow !== undefined) {
      return undefined
    }

    const node = stripRef.current

    if (!node) {
      return undefined
    }

    const updateWidth = (width: number) => {
      if (width > 0) {
        setMeasuredWidth(Math.round(width))
      }
    }

    updateWidth(node.clientWidth)

    if (typeof ResizeObserver === 'undefined') {
      return undefined
    }

    const observer = new ResizeObserver((entries) => {
      for (const entry of entries) {
        updateWidth(entry.contentRect.width)
      }
    })
    observer.observe(node)
    return () => {
      observer.disconnect()
    }
  }, [forceNarrow])

  useEffect(() => {
    if (!openMenu) {
      return undefined
    }

    const onMouseDown = (e: globalThis.MouseEvent) => {
      if (stripRef.current && !stripRef.current.contains(e.target as Node)) {
        setOpenMenu(null)
        setShowTokensInDetails(false)
      }
    }

    const onKeyDown = (e: globalThis.KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault()
        const closingMenu = openMenu
        setOpenMenu(null)
        setShowTokensInDetails(false)

        if (closingMenu === 'tokens') {
          tokenTriggerRef.current?.focus()
        }
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [openMenu])

  const isNarrow = forceNarrow !== undefined ? forceNarrow : measuredWidth > 0 && measuredWidth < NARROW_STRIP_BREAKPOINT_PX
  const isCompact = forceNarrow !== undefined ? false : measuredWidth > 0 && measuredWidth < COMPACT_STRIP_BREAKPOINT_PX
  const isActiveProcess = isTerminalActive(terminal.status)
  const visibleModels = useMemo(() => filterVisibleModels(providerStatus?.models ?? []), [providerStatus?.models])
  const currentModelObj = useMemo(() => matchModel(visibleModels, terminal.model), [visibleModels, terminal.model])
  const availableEfforts = useMemo(() => currentModelObj?.efforts ?? [], [currentModelObj])

  const providerLabel = terminalProviderLabel(terminal.provider)
  const modelLabel =
    formatShortModel(terminal.model) ||
    (currentModelObj ? formatShortModel(currentModelObj.displayName) || currentModelObj.displayName : 'Default')
  const effortText = terminal.effort?.trim()
    ? effortLabel(terminal.effort.trim())
    : currentModelObj?.defaultEffort
      ? effortLabel(currentModelObj.defaultEffort)
      : null

  const permissionText = compactPermissionText(terminal)
  const workspaceBadgeLabel = branch || compactWorkspaceName(terminal.workspacePath)
  const rawContext = agentSummary?.contextPercent ?? null
  const roundedContext =
    rawContext !== null && rawContext !== undefined ? Math.max(0, Math.min(100, Math.round(rawContext))) : null
  const contextFilledSegments =
    roundedContext === null ? 0 : roundedContext === 0 ? 0 : Math.max(1, Math.min(4, Math.round((roundedContext / 100) * 4)))
  const contextIsHot = roundedContext !== null && roundedContext > 70

  const tokenUsage = agentSummary?.tokenUsage ?? null
  const inputTokens = positiveFinite(tokenUsage?.inputTokens)
  const outputTokens = positiveFinite(tokenUsage?.outputTokens)
  const cacheReadTokens = positiveFinite(tokenUsage?.cacheReadInputTokens)
  const cacheCreationTokens = positiveFinite(tokenUsage?.cacheCreationInputTokens)
  const totalTokens = positiveFinite(tokenUsage?.totalTokens)
  const contextWindow = positiveFinite(tokenUsage?.contextWindow)
  const reportedCostUsd = terminal.provider === 'claudeCode' ? nonNegativeFinite(tokenUsage?.reportedCostUsd) : null
  const hasTokenUsage =
    inputTokens !== null ||
    outputTokens !== null ||
    cacheReadTokens !== null ||
    cacheCreationTokens !== null ||
    totalTokens !== null

  const quota = providerStatus?.quota ?? null
  const hasQuota = Boolean(quota && (quota.limited || quota.windows.length > 0))

  const canSwitchModel = Boolean(onSwitchModelEffort && visibleModels.length > 0)
  const canSwitchEffort = Boolean(onSwitchModelEffort && availableEfforts.length > 0)

  const secondaryItemCount =
    1 + // permission mode
    (workspaceBadgeLabel ? 1 : 0) +
    (roundedContext !== null ? 1 : 0) +
    (hasTokenUsage ? 1 : 0) +
    (hasQuota ? 1 : 0) +
    1 + // elapsed clock
    (isCompact && (effortText || canSwitchEffort) ? 1 : 0)

  const performSwitch = useCallback(
    async (next: { model: string; effort: string }) => {
      if (!onSwitchModelEffort) {
        return
      }

      setSwitching(true)

      try {
        await onSwitchModelEffort(terminal, next)
        setPendingSwitch(null)
      } finally {
        setSwitching(false)
      }
    },
    [onSwitchModelEffort, terminal],
  )

  const requestSwitch = (kind: 'model' | 'effort', nextModel: string, nextEffort: string, label: string) => {
    setOpenMenu(null)

    const currentModelId = terminal.model?.trim() ?? ''
    const currentEffortId = terminal.effort?.trim() ?? ''

    if (nextModel === currentModelId && nextEffort === currentEffortId) {
      return
    }

    if (isAgentCurrentlyWorking(terminal, agentSummary)) {
      setPendingSwitch({ kind, model: nextModel, effort: nextEffort, label })
      return
    }

    void performSwitch({ model: nextModel, effort: nextEffort })
  }

  const handleCopyWorkspace = (e?: MouseEvent<HTMLButtonElement>) => {
    e?.stopPropagation()
    const value = terminal.workspacePath || branch

    if (!value) {
      return
    }

    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      void navigator.clipboard.writeText(value).catch(() => undefined)
    }

    setCopiedWorkspace(true)
    window.setTimeout(() => {
      setCopiedWorkspace(false)
    }, 1500)
  }

  const showHandBack =
    !hidePrimaryAction && !terminal.isReadOnly && terminal.holdsWorkspaceLease && isActiveProcess && Boolean(onHandBack)
  const showSignIn = !hidePrimaryAction && !isActiveProcess && effectiveResumeState === 'signed_out' && Boolean(onSignIn)
  const showResume =
    !hidePrimaryAction &&
    !isActiveProcess &&
    (effectiveResumeState === 'ready' || (effectiveResumeState === null && Boolean(terminal.cliSessionId))) &&
    Boolean(onResumeTerminal)

  const renderPermission = () => (
    <span className="inline-flex shrink-0 items-center gap-1 text-[12px] text-muted-foreground">
      {terminal.isReadOnly ? (
        <Eye aria-hidden="true" className="size-3 shrink-0 text-primary" />
      ) : (
        <Shield aria-hidden="true" className="size-3 shrink-0 text-muted-foreground" />
      )}
      <span>{permissionText}</span>
    </span>
  )

  const renderWorkspace = () =>
    workspaceBadgeLabel ? (
      <button
        type="button"
        onClick={handleCopyWorkspace}
        title={terminal.workspacePath ? `Copy workspace path: ${terminal.workspacePath}` : `Copy ${workspaceBadgeLabel}`}
        aria-label={copiedWorkspace ? 'Workspace path copied' : `Copy workspace path ${workspaceBadgeLabel}`}
        className="inline-flex h-5 max-w-[168px] shrink-0 cursor-pointer items-center gap-1 rounded-pill px-1.5 font-mono text-[12px] text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
      >
        {branch ? (
          <GitBranch aria-hidden="true" className="size-3 shrink-0" />
        ) : (
          <FolderGit2 aria-hidden="true" className="size-3 shrink-0" />
        )}
        <span className="truncate">{workspaceBadgeLabel}</span>
        {copiedWorkspace ? (
          <Check aria-hidden="true" className="size-3 shrink-0 text-success" />
        ) : (
          <Copy aria-hidden="true" className="size-3 shrink-0" />
        )}
      </button>
    ) : null

  const renderContextMeter = () =>
    roundedContext !== null ? (
      <span
        data-testid="terminal-context-meter"
        aria-label={`Context ${roundedContext}%`}
        title={`Context window usage: ${roundedContext}%`}
        className={`inline-flex shrink-0 items-center gap-1.5 text-[12px] ${
          contextIsHot ? 'font-semibold text-warning' : 'text-muted-foreground'
        }`}
      >
        <span>Context</span>
        <span aria-hidden="true" className="inline-flex items-center gap-0.5">
          {[0, 1, 2, 3].map((segment) => (
            <span
              key={segment}
              className={`inline-block h-2 w-1.5 rounded-[2px] ${
                segment < contextFilledSegments ? (contextIsHot ? 'bg-warning' : 'bg-primary') : 'bg-border'
              }`}
            />
          ))}
        </span>
        <span className="font-mono tabular-nums">{roundedContext}%</span>
      </span>
    ) : null

  const renderTokenBreakdown = () => {
    const hasDetailRows =
      inputTokens !== null || outputTokens !== null || cacheReadTokens !== null || cacheCreationTokens !== null

    const contextText =
      roundedContext !== null && contextWindow !== null
        ? `${roundedContext}% · ${formatCompactTokens(contextWindow)} window`
        : roundedContext !== null
          ? `${roundedContext}%`
          : contextWindow !== null
            ? `${formatCompactTokens(contextWindow)} window`
            : null

    return (
      <div data-testid="terminal-tokens-breakdown" className="flex flex-col gap-1.5 text-[12px]">
        <dl className="m-0 flex flex-col gap-1">
          {inputTokens !== null && (
            <div className="flex items-center justify-between gap-4">
              <dt className="text-muted-foreground">Input</dt>
              <dd title={formatExactTokenCount(inputTokens)} className="m-0 font-mono tabular-nums text-foreground">
                {formatCompactTokens(inputTokens)}
              </dd>
            </div>
          )}
          {outputTokens !== null && (
            <div className="flex items-center justify-between gap-4">
              <dt className="text-muted-foreground">Output</dt>
              <dd title={formatExactTokenCount(outputTokens)} className="m-0 font-mono tabular-nums text-foreground">
                {formatCompactTokens(outputTokens)}
              </dd>
            </div>
          )}
          {cacheReadTokens !== null && (
            <div className="flex items-center justify-between gap-4">
              <dt className="text-muted-foreground">Cache read</dt>
              <dd title={formatExactTokenCount(cacheReadTokens)} className="m-0 font-mono tabular-nums text-foreground">
                {formatCompactTokens(cacheReadTokens)}
              </dd>
            </div>
          )}
          {cacheCreationTokens !== null && (
            <div className="flex items-center justify-between gap-4">
              <dt className="text-muted-foreground">Cache write</dt>
              <dd title={formatExactTokenCount(cacheCreationTokens)} className="m-0 font-mono tabular-nums text-foreground">
                {formatCompactTokens(cacheCreationTokens)}
              </dd>
            </div>
          )}
          {totalTokens !== null && (
            <div
              className={`flex items-center justify-between gap-4 ${
                hasDetailRows ? 'border-t border-border pt-1' : ''
              }`}
            >
              <dt className="font-medium text-foreground">Total</dt>
              <dd
                title={formatExactTokenCount(totalTokens)}
                className="m-0 font-mono font-medium tabular-nums text-foreground"
              >
                {formatCompactTokens(totalTokens)}
              </dd>
            </div>
          )}
          {contextText !== null && (
            <div className="flex items-center justify-between gap-4 border-t border-border pt-1">
              <dt className="text-muted-foreground">Context</dt>
              <dd className="m-0 font-mono tabular-nums text-foreground">{contextText}</dd>
            </div>
          )}
          {reportedCostUsd !== null && (
            <div className="flex items-center justify-between gap-4">
              <dt className="text-muted-foreground">Reported cost</dt>
              <dd className="m-0 font-mono tabular-nums text-foreground">{formatUsd(reportedCostUsd)}</dd>
            </div>
          )}
        </dl>
        <div className="text-[12px] text-muted-foreground">Latest reported usage</div>
      </div>
    )
  }

  const renderTokensControl = () =>
    hasTokenUsage ? (
      <div className="relative">
        <button
          ref={tokenTriggerRef}
          type="button"
          data-testid="terminal-tokens-trigger"
          aria-haspopup="dialog"
          aria-expanded={openMenu === 'tokens'}
          aria-label={
            totalTokens !== null
              ? `Session tokens ${formatCompactTokens(totalTokens)}`
              : 'Session tokens'
          }
          title={
            totalTokens !== null
              ? `Latest session usage: ${formatExactTokenCount(totalTokens)} tokens`
              : 'Show latest reported session tokens'
          }
          onClick={() => setOpenMenu((prev) => (prev === 'tokens' ? null : 'tokens'))}
          className="inline-flex h-5 shrink-0 cursor-pointer items-center gap-1 rounded-pill px-1.5 font-mono text-[12px] tabular-nums text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
        >
          <BarChart3 aria-hidden="true" className="size-3 shrink-0" />
          <span className="font-sans">Tokens</span>
          {totalTokens !== null && <span>{formatCompactTokens(totalTokens)}</span>}
          <ChevronDown aria-hidden="true" className="size-3 shrink-0" />
        </button>

        {openMenu === 'tokens' && (
          <div
            role="dialog"
            aria-label="Session tokens"
            className="absolute bottom-full left-0 z-40 mb-1.5 min-w-[230px] rounded-card border border-border bg-card p-3 text-[12px] shadow-card-drag"
          >
            {renderTokenBreakdown()}
          </div>
        )}
      </div>
    ) : null

  const renderQuotaMeter = () => {
    if (!quota || (!quota.limited && quota.windows.length === 0)) {
      return null
    }

    const tooltip = formatQuotaTooltip(quota)

    if (quota.limited) {
      return (
        <span
          data-testid="terminal-quota-meter"
          role="status"
          title={tooltip}
          aria-label={tooltip}
          className="inline-flex shrink-0 items-center gap-1 text-[12px] font-semibold text-danger"
        >
          <AlertTriangle aria-hidden="true" className="size-3 shrink-0" />
          <span>Limit reached</span>
        </span>
      )
    }

    const accessibleSummary = quota.windows
      .map((w) => `${w.name} ${Math.max(0, Math.min(100, Math.round(w.usedPercent)))}%`)
      .join(', ')

    return (
      <span
        data-testid="terminal-quota-meter"
        title={tooltip}
        aria-label={`Subscription quota: ${accessibleSummary}`}
        className="inline-flex shrink-0 items-center gap-1 font-mono text-[12px] tabular-nums"
      >
        {quota.windows.map((w, idx) => {
          const pct = Math.max(0, Math.min(100, Math.round(w.usedPercent)))
          const isDanger = w.limited || pct >= 90
          const isWarning = !isDanger && pct >= 70
          const tone = isDanger
            ? 'font-semibold text-danger'
            : isWarning
              ? 'font-semibold text-warning'
              : 'text-muted-foreground'

          return (
            <span key={w.name} className="inline-flex items-center gap-1">
              {idx > 0 && (
                <span aria-hidden="true" className="text-muted-foreground">
                  ·
                </span>
              )}
              <span className={`inline-flex items-center gap-0.5 ${tone}`}>
                {isDanger && <AlertTriangle aria-hidden="true" className="size-3 shrink-0" />}
                <span>
                  {w.name} {pct}%
                </span>
              </span>
            </span>
          )
        })}
      </span>
    )
  }

  return (
    <div
      ref={stripRef}
      role="toolbar"
      aria-label={`Terminal status and actions for ${terminal.ticketKey}`}
      onClick={(e) => e.stopPropagation()}
      className="dock-info-strip relative flex h-[28px] shrink-0 items-center gap-1.5 whitespace-nowrap border-t border-border bg-surface px-2.5 text-[12px] text-muted-foreground"
    >
      {/* Provider · Model ▾ · Effort ▾ */}
      <div className="flex shrink-0 items-center gap-1">
        {!isCompact && (
          <>
            <span className="font-medium text-foreground">{providerLabel}</span>
            <span aria-hidden="true">·</span>
          </>
        )}

        <div className="relative">
          <button
            type="button"
            disabled={!canSwitchModel || switching}
            aria-haspopup="menu"
            aria-expanded={openMenu === 'model'}
            aria-label={`Model: ${modelLabel}`}
            title={canSwitchModel ? `${providerLabel} · Switch model (resumes same session)` : `${providerLabel} · ${modelLabel}`}
            onClick={() => setOpenMenu((prev) => (prev === 'model' ? null : 'model'))}
            className="inline-flex h-5 cursor-pointer items-center gap-0.5 rounded-pill px-1.5 text-[12px] font-medium text-foreground transition-colors duration-150 hover:bg-muted disabled:cursor-default disabled:hover:bg-transparent"
          >
            <span className={`${isCompact ? 'max-w-[104px]' : 'max-w-[140px]'} truncate`}>{modelLabel}</span>
            {canSwitchModel && <ChevronDown aria-hidden="true" className="size-3 shrink-0 text-muted-foreground" />}
          </button>

          {openMenu === 'model' && canSwitchModel && (
            <div
              role="menu"
              aria-label="Choose model"
              className="absolute bottom-full left-0 z-40 mb-1.5 flex max-h-[260px] min-w-[220px] flex-col overflow-y-auto rounded-card border border-border bg-card p-1 shadow-card-drag"
            >
              {visibleModels.map((m) => {
                const isSelected = currentModelObj?.id === m.id
                const nextEffort =
                  terminal.effort && (m.efforts ?? []).includes(terminal.effort)
                    ? terminal.effort
                    : (m.defaultEffort ?? '')

                return (
                  <button
                    key={m.id}
                    type="button"
                    role="menuitemradio"
                    aria-checked={isSelected}
                    title={m.description ?? undefined}
                    onClick={() => requestSwitch('model', m.id, nextEffort, formatModelOptionLabel(m))}
                    className="flex cursor-pointer items-center justify-between gap-2 rounded-input px-2.5 py-1.5 text-left text-[12px] text-foreground transition-colors duration-150 hover:bg-muted"
                  >
                    <span className="truncate">{formatModelOptionLabel(m)}</span>
                    {isSelected && <Check aria-hidden="true" className="size-3.5 shrink-0 text-primary" />}
                  </button>
                )
              })}
            </div>
          )}
        </div>

        {!isCompact && (effortText || canSwitchEffort) && (
          <>
            <span aria-hidden="true">·</span>
            <div className="relative">
              <button
                type="button"
                disabled={!canSwitchEffort || switching}
                aria-haspopup="menu"
                aria-expanded={openMenu === 'effort'}
                aria-label={`Reasoning effort: ${effortText ?? 'Default'}`}
                title={canSwitchEffort ? 'Switch reasoning effort (resumes same session)' : (effortText ?? 'Default')}
                onClick={() => setOpenMenu((prev) => (prev === 'effort' ? null : 'effort'))}
                className="inline-flex h-5 cursor-pointer items-center gap-0.5 rounded-pill px-1.5 text-[12px] text-foreground transition-colors duration-150 hover:bg-muted disabled:cursor-default disabled:hover:bg-transparent"
              >
                <span>{effortText ?? 'Default'}</span>
                {canSwitchEffort && <ChevronDown aria-hidden="true" className="size-3 shrink-0 text-muted-foreground" />}
              </button>

              {openMenu === 'effort' && canSwitchEffort && (
                <div
                  role="menu"
                  aria-label="Choose reasoning effort"
                  className="absolute bottom-full left-0 z-40 mb-1.5 flex min-w-[160px] flex-col rounded-card border border-border bg-card p-1 shadow-card-drag"
                >
                  {availableEfforts.map((effort) => {
                    const isSelected = (terminal.effort ?? currentModelObj?.defaultEffort ?? '') === effort
                    const targetModel = terminal.model?.trim() || currentModelObj?.id || ''

                    return (
                      <button
                        key={effort}
                        type="button"
                        role="menuitemradio"
                        aria-checked={isSelected}
                        onClick={() => requestSwitch('effort', targetModel, effort, effortLabel(effort))}
                        className="flex cursor-pointer items-center justify-between gap-2 rounded-input px-2.5 py-1.5 text-left text-[12px] text-foreground transition-colors duration-150 hover:bg-muted"
                      >
                        <span>{effortLabel(effort)}</span>
                        {isSelected && <Check aria-hidden="true" className="size-3.5 shrink-0 text-primary" />}
                      </button>
                    )
                  })}
                </div>
              )}
            </div>
          </>
        )}
      </div>

      {/* Wide layout metadata items; folded into +N popover below 1100px */}
      {!isNarrow ? (
        <>
          <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-border" />
          {renderPermission()}

          {workspaceBadgeLabel && (
            <>
              <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-border" />
              {renderWorkspace()}
            </>
          )}

          {roundedContext !== null && (
            <>
              <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-border" />
              {renderContextMeter()}
            </>
          )}

          {hasTokenUsage && (
            <>
              <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-border" />
              {renderTokensControl()}
            </>
          )}

          {hasQuota && (
            <>
              <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-border" />
              {renderQuotaMeter()}
            </>
          )}

          <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-border" />
          <TerminalElapsedClock
            startedAt={terminal.startedAt}
            createdAt={terminal.createdAt}
            endedAt={terminal.endedAt}
            isRunning={isActiveProcess}
            active={active}
          />
        </>
      ) : (
        <div className="relative">
          <button
            type="button"
            data-testid="info-strip-folded-trigger"
            aria-haspopup="dialog"
            aria-expanded={openMenu === 'details'}
            aria-label={`Show ${secondaryItemCount} more session details`}
            title="Session details"
            onClick={() => {
              setOpenMenu((prev) => {
                if (prev === 'details') {
                  setShowTokensInDetails(false)
                  return null
                }

                return 'details'
              })
            }}
            className="inline-flex h-5 cursor-pointer items-center rounded-pill border border-border bg-card px-2 font-mono text-[12px] text-foreground transition-colors duration-150 hover:bg-muted"
          >
            +{secondaryItemCount}
          </button>

          {openMenu === 'details' && (
            <div
              role="dialog"
              aria-label="Session details"
              className="absolute bottom-full left-0 z-40 mb-1.5 flex min-w-[240px] flex-col gap-2 rounded-card border border-border bg-card p-3 text-[12px] shadow-card-drag"
            >
              {isCompact && (
                <div className="flex items-center justify-between gap-2">
                  <span className="text-muted-foreground">Provider</span>
                  <span className="font-medium text-foreground">{providerLabel}</span>
                </div>
              )}
              {isCompact && (effortText || canSwitchEffort) && (
                <div className="flex items-center justify-between gap-2">
                  <span className="text-muted-foreground">Reasoning</span>
                  <span className="text-foreground">{effortText ?? 'Default'}</span>
                </div>
              )}
              <div className="flex items-center justify-between gap-2">
                <span className="text-muted-foreground">Permission</span>
                {renderPermission()}
              </div>
              {workspaceBadgeLabel && (
                <div className="flex items-center justify-between gap-2">
                  <span className="text-muted-foreground">Workspace</span>
                  {renderWorkspace()}
                </div>
              )}
              {roundedContext !== null && (
                <div className="flex items-center justify-between gap-2">
                  <span className="text-muted-foreground">Context</span>
                  {renderContextMeter()}
                </div>
              )}
              {hasTokenUsage && (
                <div className="flex flex-col gap-1.5">
                  <div className="flex items-center justify-between gap-2">
                    <span className="text-muted-foreground">Tokens</span>
                    <button
                      type="button"
                      aria-expanded={showTokensInDetails}
                      onClick={() => setShowTokensInDetails((prev) => !prev)}
                      className="inline-flex h-5 cursor-pointer items-center gap-1 rounded-pill px-1.5 font-mono text-[12px] tabular-nums text-foreground transition-colors duration-150 hover:bg-muted"
                    >
                      <span>{totalTokens !== null ? formatCompactTokens(totalTokens) : 'Details'}</span>
                      <ChevronDown aria-hidden="true" className="size-3 shrink-0 text-muted-foreground" />
                    </button>
                  </div>
                  {showTokensInDetails && (
                    <div className="rounded-input border border-border bg-surface p-2">
                      {renderTokenBreakdown()}
                    </div>
                  )}
                </div>
              )}
              {hasQuota && (
                <div className="flex items-center justify-between gap-2">
                  <span className="text-muted-foreground">Quota</span>
                  {renderQuotaMeter()}
                </div>
              )}
              <div className="flex items-center justify-between gap-2">
                <span className="text-muted-foreground">Elapsed</span>
                <TerminalElapsedClock
                  startedAt={terminal.startedAt}
                  createdAt={terminal.createdAt}
                  endedAt={terminal.endedAt}
                  isRunning={isActiveProcess}
                  active={active}
                />
              </div>
            </div>
          )}
        </div>
      )}

      {/* Right side: single contextual primary action + ⋯ overflow menu */}
      <div className="ml-auto flex shrink-0 items-center gap-1.5">
        {showHandBack && onHandBack && (
          <button
            type="button"
            aria-label="Hand back to workflow"
            title="Hand back to workflow"
            onClick={() => onHandBack(terminal.terminalId)}
            className="inline-flex h-[22px] cursor-pointer items-center gap-1 rounded-pill border border-border bg-card px-2.5 text-[12px] font-medium text-foreground transition-colors duration-150 hover:bg-muted"
          >
            <RotateCcw aria-hidden="true" className="size-3 shrink-0" />
            <span>{isCompact ? 'Hand back' : 'Hand back to workflow'}</span>
          </button>
        )}

        {showSignIn && onSignIn && (
          <button
            type="button"
            onClick={() => void onSignIn(terminal.provider)}
            className="inline-flex h-[22px] cursor-pointer items-center gap-1 rounded-pill border border-warning/50 bg-card px-2.5 text-[12px] font-medium text-warning transition-colors duration-150 hover:bg-muted"
          >
            <LogIn aria-hidden="true" className="size-3 shrink-0" />
            <span>Sign in</span>
          </button>
        )}

        {showResume && onResumeTerminal && (
          <button
            type="button"
            onClick={() => onResumeTerminal(terminal)}
            className="inline-flex h-[22px] cursor-pointer items-center gap-1 rounded-pill bg-primary px-2.5 text-[12px] font-medium text-primary-foreground transition-opacity duration-150 hover:opacity-90"
          >
            <RotateCcw aria-hidden="true" className="size-3 shrink-0" />
            <span>Resume session</span>
          </button>
        )}

        <div className="relative">
          <button
            type="button"
            aria-haspopup="menu"
            aria-expanded={openMenu === 'overflow'}
            aria-label="More terminal actions"
            title="More terminal actions"
            onClick={() => setOpenMenu((prev) => (prev === 'overflow' ? null : 'overflow'))}
            className="inline-flex size-6 cursor-pointer items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
          >
            <MoreHorizontal aria-hidden="true" className="size-3.5" />
          </button>

          {openMenu === 'overflow' && (
            <div
              role="menu"
              aria-label="Terminal actions"
              className="absolute right-0 bottom-full z-40 mb-1.5 flex min-w-[220px] flex-col rounded-card border border-border bg-card p-1 shadow-card-drag"
            >
              {onOpenSearch && (
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => {
                    setOpenMenu(null)
                    onOpenSearch()
                  }}
                  className="flex cursor-pointer items-center justify-between gap-3 rounded-input px-2.5 py-1.5 text-left text-[12px] text-foreground hover:bg-muted"
                >
                  <span className="inline-flex items-center gap-2">
                    <Search aria-hidden="true" className="size-3.5 text-muted-foreground" />
                    <span>Search</span>
                  </span>
                  <kbd className="font-mono text-[12px] text-muted-foreground">Ctrl+Shift+F</kbd>
                </button>
              )}

              {onClear && (
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => {
                    setOpenMenu(null)
                    onClear()
                  }}
                  className="flex cursor-pointer items-center gap-2 rounded-input px-2.5 py-1.5 text-left text-[12px] text-foreground hover:bg-muted"
                >
                  <Eraser aria-hidden="true" className="size-3.5 text-muted-foreground" />
                  <span>Clear</span>
                </button>
              )}

              {workspaceBadgeLabel && (
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => {
                    handleCopyWorkspace()
                    setOpenMenu(null)
                  }}
                  className="flex cursor-pointer items-center gap-2 rounded-input px-2.5 py-1.5 text-left text-[12px] text-foreground hover:bg-muted"
                >
                  <Copy aria-hidden="true" className="size-3.5 text-muted-foreground" />
                  <span>Copy workspace path</span>
                </button>
              )}

              {onToggleBroadcast && (
                <button
                  type="button"
                  role="menuitemcheckbox"
                  aria-checked={broadcastEnabled}
                  onClick={() => {
                    onToggleBroadcast()
                    setOpenMenu(null)
                  }}
                  className="flex cursor-pointer items-center justify-between gap-3 rounded-input px-2.5 py-1.5 text-left text-[12px] text-foreground hover:bg-muted"
                >
                  <span className="inline-flex items-center gap-2">
                    <Radio aria-hidden="true" className={`size-3.5 ${broadcastEnabled ? 'text-primary' : 'text-muted-foreground'}`} />
                    <span>Broadcast input</span>
                  </span>
                  <span className={`text-[12px] ${broadcastEnabled ? 'font-semibold text-primary' : 'text-muted-foreground'}`}>
                    {broadcastEnabled
                      ? broadcastGroupedCount > 0
                        ? `On (${broadcastGroupedCount})`
                        : 'On'
                      : 'Off'}
                  </span>
                </button>
              )}

              {onNewSession && (
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => {
                    setOpenMenu(null)
                    onNewSession(terminal)
                  }}
                  className="flex cursor-pointer items-center gap-2 rounded-input px-2.5 py-1.5 text-left text-[12px] text-foreground hover:bg-muted"
                >
                  <Plus aria-hidden="true" className="size-3.5 text-muted-foreground" />
                  <span>New session</span>
                </button>
              )}

              {isActiveProcess && onStop && (
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => {
                    setOpenMenu(null)
                    onStop(terminal.terminalId)
                  }}
                  className="flex cursor-pointer items-center gap-2 rounded-input px-2.5 py-1.5 text-left text-[12px] text-danger hover:bg-muted"
                >
                  <Square aria-hidden="true" className="size-3.5" />
                  <span>Stop agent</span>
                </button>
              )}

              {colorsLimited && (
                <div
                  data-testid="terminal-colors-limited"
                  title={diagnosticNote ?? 'WebGL renderer unavailable; using DOM fallback'}
                  className="mt-1 flex items-center gap-2 border-t border-border px-2.5 pt-2 pb-1 text-[12px] text-warning"
                >
                  <Palette aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>Colors are limited</span>
                </div>
              )}
            </div>
          )}
        </div>
      </div>

      {/* Confirmation dialog when changing model/effort while agent is actively working */}
      {pendingSwitch && (
        <SwitchConfirmDialog
          pending={pendingSwitch}
          busy={switching}
          onConfirm={() => void performSwitch({ model: pendingSwitch.model, effort: pendingSwitch.effort })}
          onCancel={() => setPendingSwitch(null)}
        />
      )}
    </div>
  )
}

function SwitchConfirmDialog({
  pending,
  busy,
  onConfirm,
  onCancel,
}: {
  pending: PendingSwitch
  busy: boolean
  onConfirm: () => void
  onCancel: () => void
}) {
  const cancelRef = useRef<HTMLButtonElement>(null)

  useEffect(() => {
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null
    cancelRef.current?.focus()

    const onKey = (e: globalThis.KeyboardEvent) => {
      if (e.key === 'Escape' && !busy) {
        e.preventDefault()
        onCancel()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previous && previous.isConnected) {
        previous.focus()
      }
    }
  }, [busy, onCancel])

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 whitespace-normal backdrop-blur-[1px]">
      <section
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="switch-model-title"
        aria-describedby="switch-model-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-warning" />
          <div className="flex flex-col gap-1">
            <h2 id="switch-model-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              {pending.kind === 'model' ? 'Switch model and resume session?' : 'Switch reasoning effort and resume session?'}
            </h2>
            <p id="switch-model-body" className="text-[13px] leading-relaxed text-muted-foreground">
              The agent is currently working. Switching to <strong className="font-semibold text-foreground">{pending.label}</strong>{' '}
              will stop the active process and resume the same conversation.
            </p>
          </div>
        </div>

        <div className="flex flex-wrap justify-end gap-2 pt-1">
          <Button ref={cancelRef} variant="ghost" disabled={busy} onClick={onCancel} className="h-8 px-3 text-[12.5px]">
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm} className="h-8 px-3 text-[12.5px]">
            {busy && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
            <span>Switch and resume</span>
          </Button>
        </div>
      </section>
    </div>
  )
}
