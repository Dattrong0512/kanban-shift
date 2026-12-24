import { Fragment, useState } from 'react'
import { ChevronRight, TrendingDown } from 'lucide-react'
import { Button } from '../../shared/ui'
import { TestCaseDetails } from './TestCaseDetails'
import { CASE_STATUS, formatDuration } from './testFormat'
import type { TestCaseRow } from './testReportApi'
import type { WorkflowAc } from '../workflow/workflowApi'

/** Rows are added in steps, so a run with thousands of tests opens at once. */
const PAGE = 100

interface Props {
  ticketId: string
  cases: TestCaseRow[]
  openId: string | null
  onOpenChange: (id: string | null) => void
  acceptanceCriteria: WorkflowAc | null
  onRunAgain: (() => void) | null
  /** Null when the failed run is not waiting for the user. */
  onFix: (() => void) | null
  busy: boolean
}

export function TestCaseTable({ ticketId, cases, openId, onOpenChange, acceptanceCriteria, onRunAgain, onFix, busy }: Props) {
  const [limit, setLimit] = useState(PAGE)
  const left = cases.length - limit

  return (
    <div className="flex flex-col gap-2">
      <table className="w-full table-fixed border-collapse text-left text-ui">
        <thead>
          <tr className="border-b border-border text-meta text-muted-foreground">
            <th scope="col" className="py-1.5 pr-2 font-semibold">Test case</th>
            <th scope="col" className="w-28 py-1.5 pr-2 font-semibold">Status</th>
            {/* The column stays in a narrow pane, without width: a hidden one would shift the row with the details. */}
            <th scope="col" className="w-0 py-1.5 font-semibold @[480px]:w-20">
              <span className="hidden @[480px]:inline">Duration</span>
            </th>
            <th scope="col" className="w-20 py-1.5 font-semibold">View</th>
          </tr>
        </thead>
        <tbody>
          {cases.slice(0, limit).map((test) => {
            const isOpen = test.id === openId
            const status = CASE_STATUS[test.status]
            const Icon = test.regression ? TrendingDown : status.icon
            return (
              <Fragment key={test.id}>
                <tr className={`align-top ${isOpen ? '' : 'border-b border-border'}`}>
                  <th scope="row" className="py-2 pr-2 font-normal">
                    <span className="block break-words font-medium text-foreground">{test.title}</span>
                    <span className="block break-words text-meta text-muted-foreground">
                      {[test.suite, test.browser].filter(Boolean).join(' · ')}
                      <span className="@[480px]:hidden">
                        {test.suite || test.browser ? ' · ' : ''}
                        {formatDuration(test.durationMs)}
                      </span>
                    </span>
                  </th>
                  <td className="py-2 pr-2">
                    <span className="inline-flex items-center gap-1 text-foreground">
                      <Icon aria-hidden="true" className={`size-4 shrink-0 ${status.tone}`} />
                      {test.regression ? 'Regression' : status.label}
                    </span>
                  </td>
                  <td className="py-2 text-muted-foreground">
                    <span className="hidden @[480px]:inline">{formatDuration(test.durationMs)}</span>
                  </td>
                  <td className="py-1">
                    <Button
                      variant="ghost"
                      className="px-2"
                      aria-expanded={isOpen}
                      aria-label={`${isOpen ? 'Hide' : 'View'} ${test.title}`}
                      onClick={() => onOpenChange(isOpen ? null : test.id)}
                    >
                      <ChevronRight aria-hidden="true" className={`size-4 transition-transform duration-150 ${isOpen ? 'rotate-90' : ''}`} />
                      {isOpen ? 'Hide' : 'View'}
                    </Button>
                  </td>
                </tr>
                {isOpen && (
                  <tr className="border-b border-border">
                    <td colSpan={4} className="pb-4">
                      <div className="rounded-card border border-border bg-card p-3">
                        <TestCaseDetails
                          key={test.id}
                          ticketId={ticketId}
                          caseId={test.id}
                          acceptanceCriteria={acceptanceCriteria}
                          onRunAgain={onRunAgain}
                          onFix={test.status === 'failed' ? onFix : null}
                          busy={busy}
                        />
                      </div>
                    </td>
                  </tr>
                )}
              </Fragment>
            )
          })}
        </tbody>
      </table>
      {left > 0 && (
        <Button className="self-start" onClick={() => setLimit(limit + PAGE)}>
          Show {Math.min(PAGE, left)} more ({left} left)
        </Button>
      )}
    </div>
  )
}
