import { Clock, KeyRound, PauseCircle, XCircle, type LucideIcon } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { formatProviderName, formatRelativeAgo, type UsageFailure } from './usageApi'

export interface UsageFailuresCardProps {
  failures: readonly UsageFailure[]
  onShowErrors?: () => void
}

interface Reason {
  title: string
  advice: string
  Icon: LucideIcon
  tone: string
}

function describe(failure: UsageFailure): Reason {
  const agent = formatProviderName(failure.provider)
  switch (failure.reason) {
    case 'auth_expired':
      return {
        title: 'Sign-in expired',
        advice: `Open Settings → Providers and sign in to ${agent} again.`,
        Icon: KeyRound,
        tone: 'text-danger',
      }
    case 'rate_limited':
      return {
        title: 'Usage limit reached',
        advice: 'Wait for the reset, or give the step to another agent.',
        Icon: Clock,
        tone: 'text-warning',
      }
    case 'interrupted':
      return {
        title: 'Stopped before it finished',
        advice: 'Nothing to fix. The turn was cancelled or the app closed.',
        Icon: PauseCircle,
        tone: 'text-muted-foreground',
      }
    default:
      return {
        title: failure.reason === 'error' || failure.reason === 'agent_error' ? 'The agent reported an error' : failure.reason,
        advice: 'Open the ticket to read the message.',
        Icon: XCircle,
        tone: 'text-danger',
      }
  }
}

/** Why turns failed and what to do about it. Hidden when nothing failed. */
export function UsageFailuresCard({ failures, onShowErrors }: UsageFailuresCardProps) {
  if (failures.length === 0) {
    return null
  }

  const total = failures.reduce((sum, item) => sum + item.count, 0)
  return (
    <Card as="section" aria-label="Failures" className="flex flex-col gap-3 p-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 className="m-0 text-ui font-semibold text-foreground">Failures ({total.toLocaleString()})</h2>
        {onShowErrors && (
          <Button variant="secondary" onClick={onShowErrors} className="h-8 px-3 text-ui">
            Show each error
          </Button>
        )}
      </div>
      <ul className="m-0 flex list-none flex-col gap-3 p-0">
        {failures.map((failure) => {
          const { title, advice, Icon, tone } = describe(failure)
          return (
            <li key={`${failure.provider}:${failure.model ?? ''}:${failure.reason}`} className="flex items-start gap-2.5">
              <Icon aria-hidden="true" className={`mt-0.5 size-4 shrink-0 ${tone}`} />
              <div className="min-w-0 flex-1">
                <div className="text-ui font-medium text-foreground">{title}</div>
                <div className="text-meta text-muted-foreground">{advice}</div>
              </div>
              <div className="shrink-0 text-right text-meta text-muted-foreground">
                <div className="font-mono text-code tabular-nums text-foreground">
                  {failure.count.toLocaleString()} {failure.count === 1 ? 'turn' : 'turns'}
                </div>
                <div>
                  {formatProviderName(failure.provider)} · {failure.model ?? 'before a model started'} · {formatRelativeAgo(failure.lastAtMs)}
                </div>
              </div>
            </li>
          )
        })}
      </ul>
    </Card>
  )
}
