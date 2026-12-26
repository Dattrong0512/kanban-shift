import { useEffect, useMemo, useState } from 'react'
import { AlertTriangle, CheckCircle2, PauseCircle, Search, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import type { ProviderKind } from '../providers/providerApi'
import { Card } from '../../shared/ui/Card'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import {
  getUsagePage,
  formatAgentLabel,
  formatCompactTokens,
  formatDurationMs,
  formatPercent,
  formatShortDateTime,
  formatUsd,
  type UsageTurnRow,
} from './usageApi'

export interface UsageTurnsTableProps {
  paging?: { start: number; end: number; total: number; provider: ProviderKind | 'all'; projectId: string }
  mode: 'requests' | 'errors'
  rows: readonly UsageTurnRow[]
  ticketKeysById?: ReadonlyMap<string, string>
  onOpenTicket?: (ticketId: string) => void
}

type StatusFilter = 'all' | 'ok' | 'error' | 'rate_limited' | 'interrupted'

function statusMeta(status: string): { label: string; tone: ChipTone; Icon: typeof CheckCircle2 } {
  const normalized = status.toLowerCase()

  if (normalized === 'ok') {
    return { label: 'OK', tone: 'success', Icon: CheckCircle2 }
  }

  if (normalized === 'rate_limited' || normalized === 'ratelimited') {
    return { label: 'Rate limited', tone: 'warning', Icon: AlertTriangle }
  }

  if (normalized === 'interrupted') {
    return { label: 'Interrupted', tone: 'warning', Icon: PauseCircle }
  }

  return { label: 'Error', tone: 'danger', Icon: XCircle }
}

const REQUEST_STATUS_FILTERS: ReadonlyArray<{ id: StatusFilter; label: string }> = [
  { id: 'all', label: 'All' },
  { id: 'ok', label: 'OK' },
  { id: 'error', label: 'Error' },
  { id: 'rate_limited', label: 'Rate limited' },
  { id: 'interrupted', label: 'Interrupted' },
]

const EMPTY_ROWS: readonly UsageTurnRow[] = []

export function UsageTurnsTable({
  mode,
  rows: firstPage,
  paging,
  ticketKeysById,
  onOpenTicket,
}: UsageTurnsTableProps) {
  const [query, setQuery] = useState('')
  const [statusFilter, setStatusFilter] = useState<StatusFilter>('all')

  const [offset, setOffset] = useState(0)
  const [page, setPage] = useState<{ offset: number; rows: UsageTurnRow[]; error?: string } | null>(null)
  const { start, end, provider, projectId } = paging ?? {}
  useEffect(() => {
    if (!offset || start === undefined || end === undefined || provider === undefined || projectId === undefined) {
      return
    }
    const controller = new AbortController()
    getUsagePage(start, end, offset, mode === 'errors', projectId, provider, controller.signal)
      .then((rows) => {
        if (!controller.signal.aborted) {
          setPage({ offset, rows })
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setPage({ offset, rows: [], error: 'Could not load this page.' })
        }
      })
    return () => controller.abort()
  }, [offset, start, end, provider, projectId, mode])
  const rows = offset === 0 ? firstPage : page?.offset === offset ? page.rows : EMPTY_ROWS
  const loadingPage = offset !== 0 && page?.offset !== offset
  const failedPage = offset !== 0 && page?.offset === offset ? page.error : undefined
  const filtered = useMemo(() => {
    const trimmed = query.trim().toLowerCase()

    return rows.filter((row) => {
      if (mode === 'requests' && statusFilter !== 'all') {
        if (row.status.toLowerCase() !== statusFilter) {
          return false
        }
      }

      if (trimmed.length === 0) {
        return true
      }

      const ticketLabel = row.ticketKey ?? (row.ticketId ? ticketKeysById?.get(row.ticketId) : '')
      const haystack = [
        formatAgentLabel(row.provider, row.model),
        ticketLabel,
        row.status,
        row.errorCode ?? '',
      ]
        .join(' ')
        .toLowerCase()

      return haystack.includes(trimmed)
    })
  }, [rows, query, statusFilter, mode, ticketKeysById])

  const heading = mode === 'errors' ? 'Recent errors' : 'Recent requests'

  return (
    <Card as="section" aria-label={heading} className="flex flex-col gap-3.5 p-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex items-center gap-2">
          <h2 className="m-0 text-ui font-semibold text-foreground">{heading}</h2>
          <span className="rounded-pill bg-muted px-2 py-0.5 font-mono text-code tabular-nums text-muted-foreground">
            {filtered.length}
          </span>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <div className="relative">
            <Search
              aria-hidden="true"
              className="pointer-events-none absolute top-1/2 left-2.5 size-3.5 -translate-y-1/2 text-muted-foreground"
            />
            <input
              type="search"
              value={query}
              onChange={(event) => setQuery(event.target.value)}
              placeholder={mode === 'errors' ? 'Filter model, ticket, error…' : 'Filter model or ticket…'}
              aria-label={mode === 'errors' ? 'Filter errors' : 'Filter requests'}
              className="h-8 w-[220px] rounded-control border bg-background pr-3 pl-8 text-meta text-foreground placeholder:text-muted-foreground"
            />
          </div>

          {mode === 'requests' && (
            <div
              role="group"
              aria-label="Filter requests by status"
              className="inline-flex rounded-pill border border-border bg-surface p-0.5"
            >
              {REQUEST_STATUS_FILTERS.map((option) => {
                const selected = statusFilter === option.id

                return (
                  <button
                    key={option.id}
                    type="button"
                    aria-pressed={selected}
                    onClick={() => setStatusFilter(option.id)}
                    className={`cursor-pointer rounded-pill px-2.5 py-0.5 text-meta transition-colors duration-150 ease-out ${
                      selected
                        ? 'bg-card font-semibold text-foreground shadow-card'
                        : 'text-muted-foreground hover:text-foreground'
                    }`}
                  >
                    {option.label}
                  </button>
                )
              })}
            </div>
          )}
        </div>
      </div>

      {loadingPage ? (
        <p role="status" className="text-muted-foreground">Loading usage records…</p>
      ) : failedPage ? (
        <p role="alert">{failedPage}</p>
      ) : filtered.length === 0 ? (
        <div className="flex flex-col items-center justify-center gap-1.5 py-10 text-center text-ui text-muted-foreground">
          {mode === 'errors' && rows.length === 0 ? (
            <>
              <CheckCircle2 aria-hidden="true" className="size-5 text-success" />
              <span>No errors recorded in this period.</span>
            </>
          ) : (
            <span>No matching {mode === 'errors' ? 'errors' : 'requests'} found.</span>
          )}
        </div>
      ) : (
        <div className="overflow-x-auto">
          <table className="w-full border-collapse text-ui">
            <thead>
              <tr>
                <th className="border-b border-border px-2 py-1.5 text-left text-meta font-semibold text-muted-foreground">
                  Time
                </th>
                <th className="border-b border-border px-2 py-1.5 text-left text-meta font-semibold text-muted-foreground">
                  Provider / Model
                </th>
                <th className="border-b border-border px-2 py-1.5 text-left text-meta font-semibold text-muted-foreground">
                  Ticket
                </th>
                <th className="border-b border-border px-2 py-1.5 text-left text-meta font-semibold text-muted-foreground">
                  Status
                </th>
                {mode === 'errors' && (
                  <th className="border-b border-border px-2 py-1.5 text-left text-meta font-semibold text-muted-foreground">
                    Error code
                  </th>
                )}
                <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                  Tokens
                </th>
                <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                  Cache hit
                </th>
                <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                  Cost
                </th>
                <th className="border-b border-border px-2 py-1.5 text-right font-mono text-code font-semibold text-muted-foreground">
                  Duration / TTFT
                </th>
              </tr>
            </thead>
            <tbody>
              {filtered.map((row) => {
                const meta = statusMeta(row.status)
                const resolvedTicketKey =
                  row.ticketKey ?? (row.ticketId ? ticketKeysById?.get(row.ticketId) : null)

                return (
                  <tr key={row.id} className="hover:bg-surface/70">
                    <td className="whitespace-nowrap border-b border-border px-2 py-2 font-mono text-code tabular-nums text-muted-foreground">
                      {formatShortDateTime(row.atMs)}
                    </td>
                    <td className="border-b border-border px-2 py-2 text-foreground">
                      {formatAgentLabel(row.provider, row.model)}
                    </td>
                    <td className="border-b border-border px-2 py-2 font-mono text-code text-foreground">
                      {row.ticketId && resolvedTicketKey && onOpenTicket ? (
                        <button
                          type="button"
                          onClick={() => onOpenTicket(row.ticketId as string)}
                          className="cursor-pointer font-mono text-link hover:underline"
                        >
                          {resolvedTicketKey}
                        </button>
                      ) : (
                        <span>{resolvedTicketKey ?? (row.ticketId ? 'Unavailable ticket' : 'No ticket')}</span>
                      )}
                    </td>
                    <td className="border-b border-border px-2 py-2">
                      <Chip tone={meta.tone} icon={meta.Icon} className="text-meta">
                        {meta.label}
                      </Chip>
                    </td>
                    {mode === 'errors' && (
                      <td className="border-b border-border px-2 py-2 font-mono text-code text-danger">
                        {row.errorCode ?? '—'}
                      </td>
                    )}
                    <td
                      title={`Input: ${Math.round(row.inputTokens).toLocaleString()} · Output: ${Math.round(row.outputTokens).toLocaleString()}`}
                      className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground"
                    >
                      {formatCompactTokens(row.totalTokens)}
                    </td>
                    <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                      {formatPercent(row.cacheHitPercent)}
                    </td>
                    <td className="border-b border-border px-2 py-2 text-right font-mono tabular-nums text-foreground">
                      {row.costUsd === null ? (row.totalTokens ? 'No list price' : 'No tokens') : formatUsd(row.costUsd)}
                    </td>
                    <td className="whitespace-nowrap border-b border-border px-2 py-2 text-right font-mono text-code tabular-nums text-foreground">
                      <div>{formatDurationMs(row.durationMs)}</div>
                      {row.ttftMs !== null && (
                        <div className="text-muted-foreground">TTFT {formatDurationMs(row.ttftMs)}</div>
                      )}
                    </td>
                  </tr>
                )
              })}
            </tbody>
          </table>
        </div>
      )}
      {paging && paging.total > 50 && (
        <nav aria-label="Usage pages" className="flex items-center justify-end gap-2">
          <Button variant="secondary" disabled={offset === 0} onClick={() => setOffset(offset - 50)}>Previous</Button>
          <span>Page {Math.floor(offset / 50) + 1} of {Math.ceil(paging.total / 50)}</span>
          <Button variant="secondary" disabled={offset + 50 >= paging.total} onClick={() => setOffset(offset + 50)}>Next</Button>
        </nav>
      )}
    </Card>
  )
}
