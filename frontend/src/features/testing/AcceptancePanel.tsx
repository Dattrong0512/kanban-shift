import { useEffect, useState } from 'react'
import { AlertTriangle, CheckCircle2, CircleHelp, CircleSlash, Hand, Shuffle, XCircle, type LucideIcon } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Card, CardTitle } from '../../shared/ui/Card'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { Disclosure } from '../../shared/ui/Disclosure'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { confirmCriterion, getAcceptance, type AcceptanceState, type TestCase } from '../workflow/workflowApi'
import { acceptanceRows, type AcceptanceRow } from './acceptanceModel'
import type { TestPanelProps } from './panelProps'

interface StatusMeta {
  label: string
  icon: LucideIcon
  tone: ChipTone
}

const TEST_META: Record<AcceptanceRow['testState'], StatusMeta> = {
  passed: { label: 'Tests passed', icon: CheckCircle2, tone: 'success' },
  failed: { label: 'Test failed', icon: XCircle, tone: 'danger' },
  outdated: { label: 'Tests out of date', icon: AlertTriangle, tone: 'warning' },
  none: { label: 'Check by hand', icon: Hand, tone: 'warning' },
}

const REVIEW_META: Record<'met' | 'not_met' | 'unclear', StatusMeta> = {
  met: { label: 'Review: met', icon: CheckCircle2, tone: 'success' },
  not_met: { label: 'Review: not met', icon: XCircle, tone: 'danger' },
  unclear: { label: 'Review: unclear', icon: CircleHelp, tone: 'warning' },
}

const CASE_META: Record<TestCase['status'], StatusMeta> = {
  passed: { label: 'Passed', icon: CheckCircle2, tone: 'success' },
  failed: { label: 'Failed', icon: XCircle, tone: 'danger' },
  flaky: { label: 'Flaky', icon: Shuffle, tone: 'warning' },
  skipped: { label: 'Skipped', icon: CircleSlash, tone: 'neutral' },
}

function StatusChip({ meta }: { meta: StatusMeta }) {
  return (
    <Chip tone={meta.tone} icon={meta.icon}>
      {meta.label}
    </Chip>
  )
}

function CriterionItem({ row, canConfirm, onConfirm }: { row: AcceptanceRow; canConfirm: boolean; onConfirm: (confirmed: boolean) => void }) {
  const hasDetails = row.approach !== null || row.tests.length > 0 || row.review !== null
  const confirmed = row.confirmation === 'current'

  return (
    <li className="flex min-w-0 flex-col gap-2 py-3">
      <p className="break-words text-ui text-foreground">
        <span className="font-mono text-code text-muted-foreground">{row.id}</span> {row.text}
      </p>
      <div className="flex flex-wrap items-center gap-2">
        <StatusChip meta={TEST_META[row.testState]} />
        {row.review && <StatusChip meta={REVIEW_META[row.review.status]} />}
        <label className="ml-auto inline-flex cursor-pointer items-center gap-2 text-ui text-foreground">
          <input
            type="checkbox"
            checked={confirmed}
            disabled={!canConfirm}
            aria-label={`${row.id} works, checked by me`}
            onChange={(e) => onConfirm(e.target.checked)}
            className="size-4 accent-primary"
          />
          Checked by me
        </label>
      </div>
      {row.confirmation === 'outdated' && (
        <p className="flex items-start gap-1.5 text-ui text-muted-foreground">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          The code or the ticket changed after you checked this. Check it again.
        </p>
      )}
      {hasDetails && (
        <Disclosure title={`Details of ${row.id}`}>
          <dl className="flex min-w-0 flex-col gap-3 text-ui">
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
        </Disclosure>
      )}
    </li>
  )
}

/** Each acceptance criterion with its tests, its review result and the user's confirmation. It informs only and never blocks Done. */
export function AcceptancePanel({ ticketId, ticket }: TestPanelProps) {
  const { workflow } = ticket
  const [state, setState] = useState<AcceptanceState | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [reload, setReload] = useState(0)
  const visible = !!workflow?.acceptanceCriteria?.items.length
  // The code can differ after each of these, and a confirmation counts only for the code the user saw.
  const stamp = workflow
    ? `${workflow.column}:${workflow.substate}:${workflow.revision}:${workflow.tests[0]?.id ?? ''}:${workflow.acceptanceCriteria?.ticketVersion ?? 0}`
    : ''

  useEffect(() => {
    if (!visible) {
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
  }, [ticketId, visible, stamp, reload])

  if (!workflow || !visible) {
    return null
  }

  const rows = acceptanceRows(workflow, state)
  const open = rows.filter((row) => row.confirmation !== 'current' && row.testState !== 'passed').length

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

  return (
    <Card as="section" aria-label="Acceptance criteria" padding="md">
      <div className="flex min-w-0 flex-col gap-1">
        <CardTitle>Acceptance criteria</CardTitle>
        {open > 0 && (
          <p className="flex items-start gap-1.5 text-ui text-muted-foreground">
            <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
            <span>
              Warning: {open === 1 ? '1 criterion has' : `${open} criteria have`} no passing test and no check from you. This does not stop the ticket.
            </span>
          </p>
        )}
        {error && (
          <p role="alert" className="text-ui text-danger">
            {error}
          </p>
        )}
        <ul className="divide-y divide-border">
          {rows.map((row) => (
            <CriterionItem
              key={row.id}
              row={row}
              canConfirm={!saving && !!state?.fingerprint}
              onConfirm={(confirmed) => void confirm(row.id, confirmed)}
            />
          ))}
        </ul>
      </div>
    </Card>
  )
}
