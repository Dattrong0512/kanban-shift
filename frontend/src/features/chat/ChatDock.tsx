import type { ReactNode } from 'react'
import { AlertTriangle, ArrowRightLeft, RotateCcw } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { terminalProviderLabel } from '../agents/terminalApi'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import type { ChatFailure } from './useTicketChat'

interface Props {
  failure: ChatFailure | null
  busy: boolean
  onRetryFailed: () => void
  onSwitchAfterFailure: () => void
}

function resetLabel(resetsAt: number | null): string | null {
  if (!resetsAt) {
    return null
  }

  const at = new Date(resetsAt)
  const sameDay = at.toDateString() === new Date().toDateString()
  return sameDay
    ? at.toLocaleTimeString('en', { hour: '2-digit', minute: '2-digit' })
    : at.toLocaleString('en', { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })
}

function DockRow({ label, icon, title, detail, children }: { label: string; icon: ReactNode; title: string; detail?: ReactNode; children?: ReactNode }) {
  return (
    <section aria-label={label} className="flex flex-wrap items-center gap-x-3 gap-y-2 py-2.5">
      <div className="flex min-w-0 flex-1 basis-64 items-start gap-2.5">
        <span className="mt-0.5 shrink-0">{icon}</span>
        <div className="flex min-w-0 flex-col gap-0.5">
          <p className="text-[14px] font-medium text-foreground">{title}</p>
          {detail && <div className="text-[14px] leading-relaxed text-muted-foreground">{detail}</div>}
        </div>
      </div>
      {children && <div className="flex shrink-0 flex-wrap items-center gap-2">{children}</div>}
    </section>
  )
}

function FailureRow({ failure, busy, onRetry, onSwitch }: { failure: ChatFailure; busy: boolean; onRetry: () => void; onSwitch: () => void }) {
  const name = terminalProviderLabel(failure.provider)
  const reset = resetLabel(failure.resetsAt)
  const signedOut = failure.code === 'auth_expired'
  const title =
    failure.code === 'rate_limited' ? `${name} reached its usage limit` : signedOut ? `${name} sign-in expired` : `${name} could not answer`

  return (
    <DockRow
      label="Agent stopped"
      icon={<AlertTriangle aria-hidden="true" className="size-4 text-warning" />}
      title={title}
      detail={
        <>
          <p>{reset ? `Resets ${reset}.` : failure.message}</p>
          {failure.prompt && <p>Your message was not answered.</p>}
          {signedOut && <ProviderSignIn kind={failure.provider} />}
        </>
      }
    >
      {failure.prompt && (
        <Button variant="secondary" disabled={busy} onClick={onRetry}>
          <RotateCcw aria-hidden="true" className="size-4" /> Try again
        </Button>
      )}
      {failure.alternative && (
        <Button variant="secondary" disabled={busy} onClick={onSwitch}>
          <ArrowRightLeft aria-hidden="true" className="size-4" /> Switch to {terminalProviderLabel(failure.alternative)}
        </Button>
      )}
    </DockRow>
  )
}

/**
 * What needs the user now. It sits above the composer, outside the scrolling history, so it is always visible.
 */
export function ChatDock({ failure, busy, onRetryFailed, onSwitchAfterFailure }: Props) {
  if (!failure) {
    return null
  }

  return (
    <div data-testid="chat-dock" className="max-h-[40vh] shrink-0 overflow-y-auto border-t border-border bg-background">
      <div className="mx-auto flex w-full max-w-[768px] flex-col divide-y divide-border px-5">
        <FailureRow failure={failure} busy={busy} onRetry={onRetryFailed} onSwitch={onSwitchAfterFailure} />
      </div>
    </div>
  )
}
