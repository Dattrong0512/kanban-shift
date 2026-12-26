import { useMemo, useState } from 'react'
import {
  Ban,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  CircleHelp,
  Clock,
  ExternalLink,
  Loader2,
  Send,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import type { PullCheckRun } from './checkoutApi'
import { CheckLog } from './pr/CheckLog'

const CHECK_ORDER: readonly string[] = ['Failed', 'Cancelled', 'Running', 'Pending', 'Unknown', 'Passed']
const CHAT_DRAFT_PREFIX = 'kanbanshift.chatDraft.'

export interface CheckToneMeta {
  label: string
  tone: ChipTone
  icon: LucideIcon
  spin?: boolean
}

export function checkStatusMeta(status: string): CheckToneMeta {
  switch (status) {
    case 'Failed':
      return { label: 'Failed', tone: 'danger', icon: XCircle }
    case 'Cancelled':
      return { label: 'Cancelled', tone: 'neutral', icon: Ban }
    case 'Running':
      return { label: 'Running', tone: 'running', icon: Loader2, spin: true }
    case 'Pending':
      return { label: 'Pending', tone: 'warning', icon: Clock }
    case 'Passed':
      return { label: 'Passed', tone: 'success', icon: CheckCircle2 }
    default:
      return { label: 'Unknown', tone: 'neutral', icon: CircleHelp }
  }
}

export function isSafeHttpsUrl(raw: string | null | undefined, expectedHost?: string | null): raw is string {
  if (!raw) {
    return false
  }

  try {
    const parsed = new URL(raw)
    if (parsed.protocol !== 'https:') {
      return false
    }

    if (expectedHost && parsed.hostname.toLowerCase() !== expectedHost.toLowerCase()) {
      return false
    }

    return true
  } catch {
    return false
  }
}

export function formatCheckDuration(startedAt?: string | null, completedAt?: string | null): string | null {
  if (!startedAt) {
    return null
  }

  const startMs = Date.parse(startedAt)
  if (Number.isNaN(startMs)) {
    return null
  }

  const endMs = completedAt ? Date.parse(completedAt) : Date.now()
  if (Number.isNaN(endMs) || endMs < startMs) {
    return null
  }

  const totalSeconds = Math.floor((endMs - startMs) / 1000)
  if (totalSeconds < 60) {
    return `${totalSeconds}s`
  }

  const minutes = Math.floor(totalSeconds / 60)
  const seconds = totalSeconds % 60
  if (minutes < 60) {
    return seconds > 0 ? `${minutes}m ${seconds}s` : `${minutes}m`
  }

  const hours = Math.floor(minutes / 60)
  const remMinutes = minutes % 60
  return remMinutes > 0 ? `${hours}h ${remMinutes}m` : `${hours}h`
}

export function sortCheckRuns(runs: readonly PullCheckRun[]): PullCheckRun[] {
  return [...runs].sort((a, b) => {
    const ai = CHECK_ORDER.indexOf(a.status)
    const bi = CHECK_ORDER.indexOf(b.status)
    const ap = ai >= 0 ? ai : CHECK_ORDER.length
    const bp = bi >= 0 ? bi : CHECK_ORDER.length

    if (ap !== bp) {
      return ap - bp
    }

    return a.name.localeCompare(b.name)
  })
}

export function summarizeChecks(runs: readonly PullCheckRun[], fallbackStatus: string): string {
  if (runs.length === 0) {
    return fallbackStatus === 'Unknown' ? 'No checks reported yet' : `Checks: ${fallbackStatus}`
  }

  const counts = new Map<string, number>()
  for (const run of runs) {
    counts.set(run.status, (counts.get(run.status) ?? 0) + 1)
  }

  const parts: string[] = []
  for (const status of ['Failed', 'Running', 'Pending', 'Cancelled', 'Passed', 'Unknown']) {
    const n = counts.get(status)
    if (n) {
      parts.push(`${n} ${status.toLowerCase()}`)
    }
  }

  return `${parts.join(', ')} (${runs.length} total)`
}

export function formatFailedChecksMessage(failed: readonly PullCheckRun[]): string {
  const lines = ['Fix the failed CI checks on this pull request:']
  for (const check of failed) {
    const label = check.workflow ? `${check.name} (${check.workflow})` : check.name
    lines.push(check.url ? `- ${label}: ${check.url}` : `- ${label}`)
  }

  return lines.join('\n')
}

/** Places failed check names and links into the ticket chat draft and notifies the chat composer. */
export function sendChecksToTicketChat(ticketId: string, failed: readonly PullCheckRun[]): string {
  const text = formatFailedChecksMessage(failed)

  try {
    const key = `${CHAT_DRAFT_PREFIX}${ticketId}`
    const existing = localStorage.getItem(key) ?? ''
    const next = existing.trim().length > 0 ? `${existing.trimEnd()}\n\n${text}` : text
    localStorage.setItem(key, next)
  } catch {
    // Storage unavailable in restricted environments.
  }

  window.dispatchEvent(new CustomEvent('kanbanshift:chat-draft', { detail: { ticketId, text } }))
  return text
}

/** The job number of GitHub Actions or GitLab CI from the address of a check. Other services have no log here. */
export function checkIdOf(url: string | null | undefined): string | null {
  return url?.match(/\/jobs?\/(\d+)(?:[/?#]|$)/)?.[1] ?? null
}

interface PullRequestChecksProps {
  ticketId: string
  /** Lets the user read the log of a job here. */
  checkoutId?: string
  provider: 'github' | 'gitlab' | string
  host?: string | null
  overallStatus: string
  runs: readonly PullCheckRun[]
  pipelineUrl?: string | null
  collapsible?: boolean
  defaultOpen?: boolean
  onSendFailedChecks?: (message: string) => void
}

export function PullRequestChecks({
  ticketId,
  checkoutId,
  provider,
  host,
  overallStatus,
  runs,
  pipelineUrl,
  collapsible = false,
  defaultOpen = true,
  onSendFailedChecks,
}: PullRequestChecksProps) {
  const sorted = useMemo(() => sortCheckRuns(runs), [runs])
  const failed = useMemo(() => sorted.filter((r) => r.status === 'Failed'), [sorted])
  const [expanded, setExpanded] = useState(defaultOpen || failed.length > 0)
  const [sent, setSent] = useState(false)

  const overallMeta = checkStatusMeta(overallStatus)
  const summaryText = summarizeChecks(sorted, overallStatus)

  const stages = useMemo(() => {
    if (provider !== 'gitlab') {
      return []
    }

    const grouped = new Map<string, PullCheckRun[]>()
    for (const run of sorted) {
      const stage = run.workflow?.trim() || 'pipeline'
      const list = grouped.get(stage)
      if (list) {
        list.push(run)
      } else {
        grouped.set(stage, [run])
      }
    }

    return [...grouped.entries()].map(([stage, jobs]) => {
      const stageStatus = CHECK_ORDER.find((s) => jobs.some((j) => j.status === s)) ?? 'Unknown'
      return { stage, status: stageStatus, jobs }
    })
  }, [provider, sorted])

  const handleSendFailed = () => {
    const message = sendChecksToTicketChat(ticketId, failed)
    onSendFailedChecks?.(message)
    setSent(true)
  }

  const sendButton = failed.length > 0 && (
    <Button
      variant="secondary"
      onClick={handleSendFailed}
      className="h-8 px-3 text-meta"
    >
      <Send aria-hidden="true" className="size-3.5 shrink-0" />
      <span>{sent ? 'Added to chat input' : 'Send failed checks to the agent'}</span>
    </Button>
  )

  const listBody =
    sorted.length === 0 ? (
      <p className="text-meta text-muted-foreground">No check runs reported for this commit yet.</p>
    ) : provider === 'gitlab' ? (
      <div className="flex flex-col gap-3">
        {stages.map((stage) => {
          const meta = checkStatusMeta(stage.status)
          return (
            <section
              key={stage.stage}
              aria-label={`Stage ${stage.stage}`}
              className="rounded-card border border-border bg-surface/60 p-3"
            >
              <header className="mb-2 flex flex-wrap items-center justify-between gap-2">
                <span className="text-ui font-semibold text-foreground">{stage.stage}</span>
                <Chip tone={meta.tone} icon={meta.icon} spin={meta.spin}>
                  {meta.label}
                </Chip>
              </header>
              <ul className="flex flex-col divide-y divide-border/70">
                {stage.jobs.map((job, idx) => (
                  <CheckRow key={`${stage.stage}-${job.name}-${idx}`} run={job} host={host} hideWorkflow ticketId={ticketId} checkoutId={checkoutId} />
                ))}
              </ul>
            </section>
          )
        })}
      </div>
    ) : (
      <ul aria-label="Check runs" className="flex flex-col divide-y divide-border rounded-card border border-border bg-card">
        {sorted.map((run, idx) => (
          <CheckRow key={`${run.name}-${idx}`} run={run} host={host} ticketId={ticketId} checkoutId={checkoutId} />
        ))}
      </ul>
    )

  return (
    <div className="flex flex-col gap-2.5">
      <div className="flex flex-wrap items-center gap-2">
        {collapsible ? (
          <button
            type="button"
            aria-expanded={expanded}
            onClick={() => setExpanded((prev) => !prev)}
            className="inline-flex min-w-0 flex-1 cursor-pointer items-center gap-2 rounded-control py-1 text-left text-ui text-foreground hover:text-primary"
          >
            {expanded ? (
              <ChevronDown aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            ) : (
              <ChevronRight aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            )}
            <Chip tone={overallMeta.tone} icon={overallMeta.icon} spin={overallMeta.spin}>
              {overallMeta.label}
            </Chip>
            <span className="min-w-0 truncate text-meta text-muted-foreground">{summaryText}</span>
          </button>
        ) : (
          <div className="flex min-w-0 flex-1 flex-wrap items-center gap-2">
            <Chip tone={overallMeta.tone} icon={overallMeta.icon} spin={overallMeta.spin}>
              {overallMeta.label}
            </Chip>
            <span className="text-meta text-muted-foreground">{summaryText}</span>
          </div>
        )}

        {isSafeHttpsUrl(pipelineUrl, host) && (
          <a
            href={pipelineUrl}
            target="_blank"
            rel="noreferrer noopener"
            className="inline-flex items-center gap-1 text-meta font-medium text-link underline underline-offset-2"
          >
            <span>Open pipeline</span>
            <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
          </a>
        )}
      </div>

      {(!collapsible || expanded) && listBody}

      {sendButton && (
        <div className="flex flex-wrap items-center gap-2 pt-0.5">
          {sendButton}
          {sent && (
            <span role="status" className="text-meta text-success">
              Failed check details were placed in the ticket chat input.
            </span>
          )}
        </div>
      )}
    </div>
  )
}

function CheckRow({ run, host, hideWorkflow = false, ticketId, checkoutId }: {
  run: PullCheckRun
  host?: string | null
  hideWorkflow?: boolean
  ticketId: string
  checkoutId?: string
}) {
  const [logOpen, setLogOpen] = useState(false)
  const checkId = run.status === 'Failed' ? checkIdOf(run.url) : null
  const meta = checkStatusMeta(run.status)
  const Icon = meta.icon
  const duration = formatCheckDuration(run.startedAt, run.completedAt)
  const safeUrl = isSafeHttpsUrl(run.url, host) ? run.url : null

  return (
    <li className="flex flex-wrap items-center justify-between gap-2 px-3 py-2 text-ui">
      <div className="flex min-w-0 flex-1 items-center gap-2">
        <Icon
          aria-hidden="true"
          className={`size-4 shrink-0 ${
            meta.tone === 'danger'
              ? 'text-danger'
              : meta.tone === 'success'
                ? 'text-success'
                : meta.tone === 'running'
                  ? 'text-running'
                  : meta.tone === 'warning'
                    ? 'text-warning'
                    : 'text-muted-foreground'
          } ${meta.spin ? 'animate-spin motion-reduce:animate-none' : ''}`}
        />
        <span className="sr-only">{meta.label}: </span>
        <span className="min-w-0 truncate font-medium text-foreground">{run.name}</span>
        {!hideWorkflow && run.workflow && (
          <span className="hidden truncate text-meta text-muted-foreground @[440px]:inline">
            {run.workflow}
          </span>
        )}
      </div>

      <div className="flex shrink-0 items-center gap-2.5 text-meta text-muted-foreground">
        <span>{meta.label}</span>
        {duration && <span className="font-mono text-code">{duration}</span>}
        {checkoutId && checkId && (
          <button
            type="button"
            aria-expanded={logOpen}
            aria-label={`Show log of ${run.name}`}
            onClick={() => setLogOpen((prev) => !prev)}
            className="cursor-pointer font-medium text-link underline underline-offset-2"
          >
            {logOpen ? 'Hide log' : 'Show log'}
          </button>
        )}
        {safeUrl && (
          <a
            href={safeUrl}
            target="_blank"
            rel="noreferrer noopener"
            aria-label={`Open log for ${run.name}`}
            className="inline-flex items-center gap-1 text-link underline underline-offset-2"
          >
            <span>Log</span>
            <ExternalLink aria-hidden="true" className="size-3 shrink-0" />
          </a>
        )}
      </div>
      {logOpen && checkoutId && checkId && <CheckLog ticketId={ticketId} checkoutId={checkoutId} checkId={checkId} className="w-full" />}
    </li>
  )
}
