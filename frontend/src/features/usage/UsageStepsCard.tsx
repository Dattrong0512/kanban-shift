import { Fragment, useId, useState } from 'react'
import { ChevronDown, ChevronRight } from 'lucide-react'
import { Card } from '../../shared/ui/Card'
import { ProgressTrack } from './UsageCharts'
import {
  formatCompactTokens,
  formatDurationMs,
  formatPercent,
  formatUsd,
  type ReworkUsage,
  type StepUsage,
  type TicketStepUsage,
  type UsageAmount,
  type UsageBreakdown,
} from './usageApi'

const STEP_LABELS: Record<string, string> = {
  explain: 'Explain',
  plan: 'Plan',
  planReview: 'Plan Review',
  implement: 'Implement',
  testing: 'Testing',
  codeReview: 'Code Review',
  browserQa: 'Browser QA',
}

const TICKETS_AT_FIRST = 10
const HEAD = 'border-b border-border px-2 py-1.5 text-meta font-semibold text-muted-foreground'
const CELL = 'border-b border-border px-2 py-2'
const NUMBER = `${CELL} text-right font-mono tabular-nums whitespace-nowrap`

function stepLabel(step: string | null | undefined): string {
  return step ? (STEP_LABELS[step] ?? step) : 'Unattributed'
}

function share(part: UsageAmount, total: number): number {
  return total > 0 ? (part.tokens / total) * 100 : 0
}

interface Props {
  breakdown: UsageBreakdown
  onOpenTicket?: (ticketId: string) => void
}

/** The period totals split by workflow step, and per ticket with the share of repeated work. */
export function UsageStepsCard({ breakdown, onOpenTicket }: Props) {
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set())
  const [showAll, setShowAll] = useState(false)
  const baseId = useId()
  const total = breakdown.steps.reduce((sum, s) => sum + s.amount.tokens, 0)
  const tickets = showAll ? breakdown.tickets : breakdown.tickets.slice(0, TICKETS_AT_FIRST)

  const toggle = (key: string) => {
    setOpen((old) => {
      const next = new Set(old)

      if (!next.delete(key)) {
        next.add(key)
      }

      return next
    })
  }

  return (
    <Card as="section" aria-label="Usage by step" className="flex flex-col gap-4 p-4">
      <div className="flex flex-col gap-0.5">
        <h2 className="m-0 text-ui font-semibold text-foreground">Usage by step</h2>
        <p className="m-0 text-meta text-muted-foreground">
          Unattributed is chat, terminals and anything that matches no step run. Time leaves out subagents.
        </p>
      </div>

      <div className="overflow-x-auto">
        <table className="w-full border-collapse text-ui text-foreground">
          <caption className="sr-only">Usage by workflow step</caption>
          <thead>
            <tr>
              <th scope="col" className={`${HEAD} text-left`}>Step</th>
              <AmountHeads />
              <th scope="col" className={`${HEAD} w-1/4 text-left`}>Share of tokens</th>
            </tr>
          </thead>
          <tbody>
            {breakdown.steps.map((row) => {
              const percent = share(row.amount, total)
              return (
                <tr key={row.step ?? 'none'}>
                  <th scope="row" className={`${CELL} text-left font-medium whitespace-nowrap`}>{stepLabel(row.step)}</th>
                  <AmountCells amount={row.amount} />
                  <td className={CELL}>
                    <div className="flex min-w-24 items-center gap-2">
                      <ProgressTrack percent={percent} tone="primary" heightClass="h-1.5" ariaLabel={`${stepLabel(row.step)}: ${formatPercent(percent)}`} />
                      <span className="w-12 shrink-0 text-right font-mono text-code tabular-nums">{formatPercent(percent)}</span>
                    </div>
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>

      <ReworkLine rework={breakdown.rework} total={total} />

      <div className="flex flex-col gap-2">
        <h3 className="m-0 text-meta font-semibold text-muted-foreground">Steps and rework by ticket</h3>
        <div className="overflow-x-auto">
          <table className="w-full border-collapse text-ui text-foreground">
            <caption className="sr-only">Usage by ticket and step</caption>
            <thead>
              <tr>
                <th scope="col" className={`${HEAD} text-left`}>Ticket</th>
                <AmountHeads />
                <th scope="col" className={`${HEAD} text-right`}>Rework</th>
              </tr>
            </thead>
            <tbody>
              {tickets.map((ticket, index) => {
                const key = ticket.ticketId ?? 'none'
                const expanded = open.has(key)
                const detailId = `${baseId}-${index}`
                return (
                  <Fragment key={key}>
                    <tr>
                      <td className={CELL}>
                        <TicketName ticket={ticket} expanded={expanded} detailId={detailId} onToggle={() => toggle(key)} onOpenTicket={onOpenTicket} />
                      </td>
                      <AmountCells amount={ticket.total} />
                      <td className={NUMBER}>{formatPercent(share(ticket.rework.rework, ticket.total.tokens))}</td>
                    </tr>
                    {expanded && (
                      <tr id={detailId}>
                        <td colSpan={6} className="border-b border-border bg-surface px-3 py-2">
                          <TicketSteps steps={ticket.steps} />
                          <ReworkLine rework={ticket.rework} total={ticket.total.tokens} />
                        </td>
                      </tr>
                    )}
                  </Fragment>
                )
              })}
            </tbody>
          </table>
        </div>
        {breakdown.tickets.length > TICKETS_AT_FIRST && (
          <button type="button" onClick={() => setShowAll(!showAll)} className="cursor-pointer self-start text-ui text-link hover:underline">
            {showAll ? 'Show fewer tickets' : `Show all ${breakdown.tickets.length} rows`}
          </button>
        )}
      </div>
    </Card>
  )
}

function AmountHeads() {
  return (
    <>
      <th scope="col" className={`${HEAD} text-right`}>Requests</th>
      <th scope="col" className={`${HEAD} text-right`}>Tokens</th>
      <th scope="col" className={`${HEAD} text-right`}>Time</th>
      <th scope="col" className={`${HEAD} text-right`}>Estimated API cost</th>
    </>
  )
}

function AmountCells({ amount }: { amount: UsageAmount }) {
  return (
    <>
      <td className={NUMBER}>{amount.requests.toLocaleString()}</td>
      <td className={NUMBER}>{formatCompactTokens(amount.tokens)}</td>
      <td className={NUMBER}>{formatDurationMs(amount.timeMs)}</td>
      <td className={NUMBER}>{formatUsd(amount.costUsd)}</td>
    </>
  )
}

interface TicketNameProps {
  ticket: TicketStepUsage
  expanded: boolean
  detailId: string
  onToggle: () => void
  onOpenTicket?: (ticketId: string) => void
}

function TicketName({ ticket, expanded, detailId, onToggle, onOpenTicket }: TicketNameProps) {
  const name = ticket.ticketId ? (ticket.ticketKey ?? 'Unavailable ticket') : 'No ticket'
  const Icon = expanded ? ChevronDown : ChevronRight
  const id = ticket.ticketId

  return (
    <span className="flex items-center gap-1">
      <button
        type="button"
        aria-expanded={expanded}
        aria-controls={expanded ? detailId : undefined}
        aria-label={`Steps of ${name}`}
        onClick={onToggle}
        className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted"
      >
        <Icon aria-hidden="true" className="size-4" />
      </button>
      {id && onOpenTicket ? (
        <button
          type="button"
          title={ticket.ticketTitle ?? undefined}
          onClick={() => onOpenTicket(id)}
          className="cursor-pointer font-mono text-code whitespace-nowrap text-link hover:underline"
        >
          {name}
        </button>
      ) : (
        <span title={ticket.ticketTitle ?? undefined} className="font-mono text-code whitespace-nowrap">
          {name}
        </span>
      )}
    </span>
  )
}

function TicketSteps({ steps }: { steps: StepUsage[] }) {
  return (
    <ul className="m-0 flex list-none flex-col gap-1 p-0 text-meta">
      {steps.map((row) => (
        <li key={row.step ?? 'none'} className="flex flex-wrap gap-x-3">
          <span className="w-28 font-medium text-foreground">{stepLabel(row.step)}</span>
          <span className="tabular-nums text-muted-foreground">
            {row.amount.requests.toLocaleString()} req · {formatCompactTokens(row.amount.tokens)} tokens · {formatDurationMs(row.amount.timeMs)} ·{' '}
            {formatUsd(row.amount.costUsd)}
          </span>
        </li>
      ))}
    </ul>
  )
}

function ReworkLine({ rework, total }: { rework: ReworkUsage; total: number }) {
  const parts = [
    { label: 'First runs', amount: rework.firstRuns },
    { label: 'Rework', amount: rework.rework },
    { label: 'Unattributed', amount: rework.unattributed },
  ]

  return (
    <dl
      title="Rework is every repeat of a step for the same request: fixes after a failed test or review, and retries."
      className="m-0 flex flex-wrap gap-x-5 gap-y-1 py-1 text-meta"
    >
      {parts.map((part) => (
        <div key={part.label} className="flex gap-1.5">
          <dt className="font-semibold text-muted-foreground">{part.label}</dt>
          <dd className="m-0 tabular-nums text-foreground">
            {formatPercent(share(part.amount, total))} · {formatCompactTokens(part.amount.tokens)} tokens · {formatUsd(part.amount.costUsd)}
          </dd>
        </div>
      ))}
    </dl>
  )
}
