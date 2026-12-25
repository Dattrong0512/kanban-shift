import { Fragment, useEffect, useState } from 'react'
import { AlertTriangle, CheckCircle2, ChevronRight, CircleHelp, CircleSlash, Clock, Shuffle, XCircle, type LucideIcon } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { confirmCriterion, getAcceptance, type AcceptanceState, type TestCase } from '../workflow/workflowApi'
import { acceptanceCounts, acceptanceRows, type AcceptanceRow, type AcceptanceStatus } from './acceptanceModel'
import type { TestPanelProps } from './panelProps'

interface StatusMeta {
  label: string
  icon: LucideIcon
  tone: ChipTone
  chipClass?: string
}

const STATUS_META: Record<AcceptanceStatus, StatusMeta> = {
  verified: { label: 'Verified', icon: CheckCircle2, tone: 'success', chipClass: 'bg-tint-green/80 border-success/25' },
  failed: { label: 'Failed', icon: XCircle, tone: 'danger' },
  unclear: { label: 'Unclear', icon: CircleHelp, tone: 'warning', chipClass: 'bg-tint-amber/80 border-warning/25' },
  unverified: { label: 'Unverified', icon: Clock, tone: 'warning', chipClass: 'bg-tint-amber/80 border-warning/25' },
  outdated: { label: 'Outdated', icon: AlertTriangle, tone: 'warning', chipClass: 'bg-tint-amber/80 border-warning/25' },
}

const REVIEW_LABEL: Record<'met' | 'not_met' | 'unclear', string> = {
  met: 'Review: met',
  not_met: 'Review: not met',
  unclear: 'Review: unclear',
}

const CASE_META: Record<TestCase['status'], StatusMeta> = {
  passed: { label: 'Passed', icon: CheckCircle2, tone: 'success' },
  failed: { label: 'Failed', icon: XCircle, tone: 'danger' },
  flaky: { label: 'Flaky', icon: Shuffle, tone: 'warning' },
  skipped: { label: 'Skipped', icon: CircleSlash, tone: 'neutral' },
}

function StatusChip({ meta }: { meta: StatusMeta }) {
  return (
    <Chip tone={meta.tone} icon={meta.icon} className={meta.chipClass}>
      {meta.label}
    </Chip>
  )
}

function evidenceSummary(row: AcceptanceRow): string {
  const parts: string[] = []

  if (row.tests.length > 0) {
    parts.push(row.tests.length === 1 ? '1 test' : `${row.tests.length} tests`)
  }

  if (row.review) {
    parts.push(REVIEW_LABEL[row.review.status])
  }

  if (row.confirmation === 'current') {
    parts.push('Checked by me')
  }

  return parts.length > 0 ? parts.join(' · ') : '—'
}

function CriterionDetails({ row }: { row: AcceptanceRow }) {
  return (
    <dl className="flex min-w-0 flex-col gap-3 rounded-card border border-border bg-surface p-3 text-ui">
      {row.approach && (
        <div>
          <dt className="font-medium text-foreground">Plan</dt>
          <dd className="break-words text-muted-foreground">
            <InlineCodeText text={row.approach} />
          </dd>
        </div>
      )}
      {row.tests.length > 0 && (
        <div>
          <dt className="font-medium text-foreground">Tests</dt>
          <dd>
            <ul className="flex flex-col gap-1.5 pt-1">
              {row.tests.map((test) => (
                <li key={test.id} className="flex flex-wrap items-center gap-2">
                  <StatusChip meta={CASE_META[test.status]} />
                  <span className="min-w-0 break-words text-muted-foreground">{test.title}</span>
                </li>
              ))}
            </ul>
          </dd>
        </div>
      )}
      {row.review && (
        <div>
          <dt className="font-medium text-foreground">Code review</dt>
          <dd className="break-words text-muted-foreground">
            <InlineCodeText text={row.review.evidence} />
          </dd>
        </div>
      )}
    </dl>
  )
}

interface Props extends TestPanelProps {
  /** Reports verified/total counts to the parent summary tiles. */
  onCountsChange?: (counts: { verified: number; total: number }) => void
}

/** Acceptance Criteria section: verified count, progress bar, responsive table/list, details and user confirmation. */
export function AcceptancePanel({ ticketId, ticket, onCountsChange }: Props) {
  const { workflow } = ticket
  const [state, setState] = useState<AcceptanceState | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [reload, setReload] = useState(0)
  const [openIds, setOpenIds] = useState<ReadonlySet<string>>(new Set())

  const itemsCount = workflow?.acceptanceCriteria?.items.length ?? 0
  const hasItems = itemsCount > 0
  // The code can differ after each of these, and a confirmation counts only for the code the user saw.
  const stamp = workflow
    ? `${workflow.column}:${workflow.substate}:${workflow.revision}:${workflow.tests[0]?.id ?? ''}:${workflow.acceptanceCriteria?.ticketVersion ?? 0}`
    : ''

  useEffect(() => {
    if (!hasItems) {
      return
    }

    let active = true

    getAcceptance(ticketId)
      .then((next) => {
        if (active) {
          setState(next)
        }
      })
      .catch((e: unknown) => {
        if (active) {
          setError(apiErrorMessage(e, 'Could not load your checks.'))
        }
      })

    return () => {
      active = false
    }
  }, [ticketId, hasItems, stamp, reload])

  const rows = workflow ? acceptanceRows(workflow, state) : []
  const { verified, total } = acceptanceCounts(rows)

  useEffect(() => {
    onCountsChange?.({ verified, total })
  }, [verified, total, onCountsChange])

  if (!workflow) {
    return null
  }

  const toggleDetails = (id: string) => {
    setOpenIds((prev) => {
      const next = new Set(prev)

      if (!next.delete(id)) {
        next.add(id)
      }

      return next
    })
  }

  const confirm = async (criterionId: string, confirmed: boolean) => {
    if (!state) {
      return
    }

    setSaving(true)
    setError(null)

    try {
      setState(await confirmCriterion(ticketId, criterionId, confirmed, state))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save your check.'))
      setReload((value) => value + 1)
    } finally {
      setSaving(false)
    }
  }

  const percent = total > 0 ? Math.round((verified / total) * 100) : 0
  const openCount = total - verified

  return (
    <section aria-label="Acceptance Criteria" className="@container flex flex-col gap-3">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h2 className="text-title font-semibold text-foreground">Acceptance Criteria</h2>
        <span className="text-meta tabular-nums text-muted-foreground">
          {verified} of {total} verified
        </span>
      </div>

      {hasItems && (
        <div
          role="progressbar"
          aria-label="Acceptance criteria verified"
          aria-valuemin={0}
          aria-valuemax={total}
          aria-valuenow={verified}
          className="h-1.5 w-full overflow-hidden rounded-pill bg-muted"
        >
          <svg aria-hidden="true" viewBox="0 0 100 6" preserveAspectRatio="none" className="block h-full w-full">
            <rect
              x="0"
              y="0"
              width={percent}
              height="6"
              rx="3"
              className={verified === total ? 'fill-success' : 'fill-primary'}
            />
          </svg>
        </div>
      )}

      {hasItems && openCount > 0 && (
        <p className="flex items-start gap-1.5 text-meta text-muted-foreground">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          <span>
            {openCount === 1 ? '1 criterion has' : `${openCount} criteria have`} no passing test and no check from you. This does not stop the ticket.
          </span>
        </p>
      )}

      {error && (
        <p role="alert" className="text-ui text-danger">
          {error}
        </p>
      )}

      {!hasItems ? (
        <p className="text-ui text-muted-foreground">No acceptance criteria on this ticket.</p>
      ) : (
        <table className="block w-full border-collapse text-left text-ui @[540px]:table">
          <thead className="hidden border-b border-border text-meta text-muted-foreground @[540px]:table-header-group">
            <tr className="@[540px]:table-row">
              <th scope="col" className="w-20 py-2 pr-3 font-semibold">
                ID
              </th>
              <th scope="col" className="py-2 pr-3 font-semibold">
                Requirement
              </th>
              <th scope="col" className="w-44 py-2 pr-3 font-semibold">
                Evidence
              </th>
              <th scope="col" className="w-32 py-2 font-semibold">
                Status
              </th>
            </tr>
          </thead>
          <tbody className="block divide-y divide-border @[540px]:table-row-group">
            {rows.map((row) => {
              const hasDetails = row.approach !== null || row.tests.length > 0 || row.review !== null
              const isOpen = openIds.has(row.id)
              const confirmed = row.confirmation === 'current'
              const statusMeta = STATUS_META[row.status]

              return (
                <Fragment key={row.id}>
                  <tr className="flex flex-col gap-2 py-3 @[540px]:table-row @[540px]:align-top">
                    <td className="flex items-center justify-between gap-2 @[540px]:table-cell @[540px]:py-3 @[540px]:pr-3">
                      <span className="font-mono text-code text-muted-foreground">{row.id}</span>
                    </td>
                    <td className="block min-w-0 @[540px]:table-cell @[540px]:py-3 @[540px]:pr-3">
                      <p className="break-words text-ui text-foreground">{row.text}</p>
                      {row.confirmation === 'outdated' && (
                        <p className="mt-1 flex items-start gap-1.5 text-meta text-muted-foreground">
                          <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
                          <span>The code or the ticket changed after you checked this. Check it again.</span>
                        </p>
                      )}
                      {hasDetails && (
                        <button
                          type="button"
                          aria-expanded={isOpen}
                          onClick={() => toggleDetails(row.id)}
                          className="mt-1.5 inline-flex cursor-pointer items-center gap-1 rounded-control text-meta font-medium text-muted-foreground hover:text-foreground"
                        >
                          <ChevronRight
                            aria-hidden="true"
                            className={`size-3.5 shrink-0 transition-transform duration-150 ease-out ${isOpen ? 'rotate-90' : ''}`}
                          />
                          Details of {row.id}
                        </button>
                      )}
                    </td>
                    <td className="block @[540px]:table-cell @[540px]:py-3 @[540px]:pr-3">
                      <div className="flex flex-wrap items-center gap-x-3 gap-y-1.5 @[540px]:flex-col @[540px]:items-start">
                        <span className="text-meta text-muted-foreground">
                          <span className="font-medium @[540px]:hidden">Evidence: </span>
                          {evidenceSummary(row)}
                        </span>
                        <label className="inline-flex cursor-pointer items-center gap-2 text-meta text-foreground">
                          <input
                            type="checkbox"
                            checked={confirmed}
                            disabled={saving || !state?.fingerprint}
                            aria-label={`${row.id} works, checked by me`}
                            onChange={(e) => void confirm(row.id, e.target.checked)}
                            className="size-4 accent-primary"
                          />
                          Checked by me
                        </label>
                      </div>
                    </td>
                    <td className="block @[540px]:table-cell @[540px]:py-3">
                      <StatusChip meta={statusMeta} />
                    </td>
                  </tr>
                  {hasDetails && isOpen && (
                    <tr className="block pb-3 @[540px]:table-row">
                      <td colSpan={4} className="block @[540px]:table-cell @[540px]:pb-3">
                        <CriterionDetails row={row} />
                      </td>
                    </tr>
                  )}
                </Fragment>
              )
            })}
          </tbody>
        </table>
      )}
    </section>
  )
}
