import { memo, useEffect, useRef, type ReactNode } from 'react'
import { AlertTriangle, ArrowUpCircle, CheckCircle2, Loader2, RefreshCw, X } from 'lucide-react'
import { useRealtime, type Realtime } from '../../lib/realtime'
import type { AppUpdateState } from './updateApi'
import {
  formatVersion,
  registerNavbarUpdateButton,
  shouldRenderFeedbackForVariant,
  useAppUpdate,
  type AppUpdateSource,
} from './useAppUpdate'

export interface UpdateButtonProps {
  variant?: AppUpdateSource
  realtime?: Realtime | null
}

const PILL_BASE =
  'inline-flex shrink-0 items-center rounded-pill border border-primary/35 bg-primary/10 px-2 text-meta font-medium text-primary'

function activeMeta(
  state: AppUpdateState,
  progressPercent: number | null,
  latestVersion: string | null,
): [string, string] {
  if (state === 'checking') {
    return ['Checking…', 'Checking for updates']
  }

  if (state === 'verifying') {
    return ['Verifying…', 'Verifying update']
  }

  if (state === 'restarting') {
    const version = formatVersion(latestVersion)
    return ['Restarting…', version ? `Restarting to apply ${version}` : 'Restarting to apply update']
  }

  if (typeof progressPercent === 'number' && Number.isFinite(progressPercent)) {
    const pct = Math.max(0, Math.min(100, Math.round(progressPercent)))
    return [`${pct}%`, `Downloading update (${pct}%)`]
  }

  return ['Updating…', 'Downloading update']
}

/**
 * Compact top-right one-click Update & Restart button.
 * Leaf memo component backed by an external store so TopBar, WorkspaceNavbar, and AppShell never re-render on update ticks.
 */
export const UpdateButton = memo(function UpdateButton({ variant = 'topbar', realtime }: UpdateButtonProps) {
  const contextRealtime = useRealtime()
  const { status, state, busy, feedback, feedbackSource, triggerUpdateAndRestart, dismissFeedback } = useAppUpdate(
    realtime ?? contextRealtime,
  )

  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  useEffect(() => {
    if (variant !== 'navbar') {
      return undefined
    }

    return registerNavbarUpdateButton()
  }, [variant])

  const showPopover = feedback !== null && shouldRenderFeedbackForVariant(variant, feedbackSource)

  useEffect(() => {
    if (!showPopover) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (!containerRef.current?.contains(event.target as Node)) {
        dismissFeedback()
      }
    }

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        dismissFeedback()
        triggerRef.current?.focus()
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    window.addEventListener('keydown', onKeyDown, true)

    return () => {
      window.removeEventListener('mousedown', onMouseDown)
      window.removeEventListener('keydown', onKeyDown, true)
    }
  }, [showPopover, dismissFeedback])

  const isTopbar = variant === 'topbar'
  const pillSize = isTopbar ? 'h-7' : 'h-6'
  const pillIcon = isTopbar ? 'size-3.5 shrink-0' : 'size-3 shrink-0'
  const latestLabel = formatVersion(status?.latestVersion)
  const currentLabel = formatVersion(status?.currentVersion)
  const showAvailablePill = !busy && Boolean(status?.updateAvailable)
  const safeReleaseUrl = feedback?.releaseUrl?.startsWith('https://') ? feedback.releaseUrl : null

  const handleClick = () => {
    void triggerUpdateAndRestart(variant)
  }

  let ariaLabel: string
  let title: string
  let className: string
  let content: ReactNode

  if (busy) {
    const [label, aria] = activeMeta(state, status?.progressPercent ?? null, status?.latestVersion ?? null)
    ariaLabel = aria
    title = aria
    className = `${PILL_BASE} ${pillSize} cursor-wait gap-1.5`
    content = (
      <>
        <Loader2 aria-hidden="true" className={`${pillIcon} animate-spin`} />
        <span>{label}</span>
      </>
    )
  } else if (showAvailablePill) {
    const label = latestLabel ? `Update to ${latestLabel} and restart` : 'Update and restart'
    ariaLabel = label
    title = label
    className = `${PILL_BASE} ${pillSize} cursor-pointer gap-1 transition-colors duration-150 hover:bg-primary/15`
    content = (
      <>
        <ArrowUpCircle aria-hidden="true" className={pillIcon} />
        <span>Update</span>
      </>
    )
  } else {
    ariaLabel = 'Check for updates'
    title =
      status?.state === 'upToDate' && currentLabel ? `Up to date (${currentLabel})` : 'Check for updates & restart'
    className = isTopbar
      ? 'inline-flex h-9 w-9 md:w-auto gap-1 px-2 text-meta shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground'
      : 'inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground'
    content = (
      <>
        <ArrowUpCircle aria-hidden="true" className={isTopbar ? 'size-4' : 'size-3.5'} />
        {isTopbar && <span className="hidden md:inline">Check for updates</span>}
      </>
    )
  }

  return (
    <div ref={containerRef} className="relative inline-flex items-center">
      <button
        ref={triggerRef}
        type="button"
        disabled={busy}
        aria-busy={busy ? 'true' : undefined}
        aria-label={ariaLabel}
        title={title}
        data-testid="app-update-button"
        onClick={busy ? undefined : handleClick}
        className={className}
      >
        {content}
      </button>

      {showPopover && feedback && (
        <div
          role={feedback.kind === 'error' ? 'alert' : 'status'}
          data-testid="app-update-popover"
          className="absolute top-full right-0 z-50 mt-1.5 w-64 rounded-lg border border-border bg-card p-2.5 text-left text-meta text-foreground shadow-card-drag"
        >
          <div className="flex items-start gap-2">
            {feedback.kind === 'error' ? (
              <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-danger" />
            ) : feedback.kind === 'manual' ? (
              <ArrowUpCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-primary" />
            ) : (
              <CheckCircle2 aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-success" />
            )}

            <p className="min-w-0 flex-1 leading-snug text-foreground">{feedback.message}</p>

            <button
              type="button"
              aria-label="Dismiss update notice"
              title="Dismiss"
              onClick={dismissFeedback}
              className="inline-flex size-5 shrink-0 cursor-pointer items-center justify-center rounded text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <X aria-hidden="true" className="size-3.5" />
            </button>
          </div>

          {feedback.kind === 'error' && (
            <div className="mt-2 flex justify-end">
              <button
                type="button"
                onClick={handleClick}
                className="inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-md border border-border bg-surface px-2.5 text-meta font-medium text-foreground transition-colors duration-150 hover:bg-muted"
              >
                <RefreshCw aria-hidden="true" className="size-3 shrink-0" />
                <span>Retry</span>
              </button>
            </div>
          )}

          {feedback.kind === 'manual' && safeReleaseUrl && (
            <div className="mt-2 flex justify-end">
              <a
                href={safeReleaseUrl}
                target="_blank"
                rel="noopener noreferrer"
                className="text-meta font-medium text-link underline-offset-2 hover:underline"
              >
                View release
              </a>
            </div>
          )}
        </div>
      )}
    </div>
  )
})
