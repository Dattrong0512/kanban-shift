import { useEffect, useState, type ReactNode } from 'react'
import { Code2, Loader2, RotateCcw, Sparkles, TrendingDown } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button, Disclosure } from '../../shared/ui'
import { relativeTime } from '../board/cardMeta'
import type { WorkflowAc } from '../workflow/workflowApi'
import { AssertionDiff } from './AssertionDiff'
import { EvidenceList } from './EvidenceList'
import { CASE_STATUS, formatDuration } from './testFormat'
import { getTestCase, getTestCode, type TestCaseDetail, type TestCode } from './testReportApi'

interface Props {
  ticketId: string
  caseId: string
  acceptanceCriteria: WorkflowAc | null
  /** Null when the tests cannot run now. */
  onRunAgain: (() => void) | null
  /** Null when this failure is not waiting for the user. */
  onFix: (() => void) | null
  busy: boolean
}

const isShort = (text: string) => text.length <= 120 && !text.includes('\n')

/** One test: what went wrong, the evidence and how it did in earlier runs. Mount it with the case id as key. */
export function TestCaseDetails({ ticketId, caseId, acceptanceCriteria, onRunAgain, onFix, busy }: Props) {
  const [detail, setDetail] = useState<TestCaseDetail | null>(null)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    const abort = new AbortController()
    getTestCase(ticketId, caseId, abort.signal)
      .then(setDetail)
      .catch((e: unknown) => {
        if (!abort.signal.aborted) {
          setError(apiErrorMessage(e, 'Could not load this test.'))
        }
      })
    return () => abort.abort()
  }, [ticketId, caseId])

  if (error) {
    return (
      <p role="alert" className="text-ui text-danger">
        {error}
      </p>
    )
  }

  if (!detail) {
    return (
      <p role="status" className="flex items-center gap-1.5 text-ui text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
        Loading test…
      </p>
    )
  }

  const { case: test, evidence, history } = detail
  const passedBefore = test.regression ? history.slice(1).find((h) => h.status === 'passed') : undefined
  const { expected, actual } = test

  return (
    <div className="flex flex-col gap-4">
      {test.regression && (
        <p className="flex items-center gap-1.5 text-ui font-medium text-foreground">
          <TrendingDown aria-hidden="true" className="size-4 shrink-0 text-danger" />
          Regression{passedBefore ? ` · Previously passed in Run #${passedBefore.runNumber}` : ''}
        </p>
      )}
      {test.status === 'flaky' && (
        <p className="text-ui text-foreground">Failed first and passed when it ran again. This is not a clean pass.</p>
      )}

      <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-1.5 text-ui">
        {expected !== null && isShort(expected) && <Fact label="Expected" mono>{expected}</Fact>}
        {actual !== null && isShort(actual) && <Fact label="Actual" mono>{actual}</Fact>}
        {test.file && <Fact label="Location" mono>{test.line ? `${test.file}:${test.line}` : test.file}</Fact>}
        {test.criterionIds.length > 0 && (
          <Fact label="Related AC">
            {test.criterionIds.map((id) => {
              const text = acceptanceCriteria?.items.find((item) => item.key === id)?.text
              return (
                <span key={id} className="block">
                  {text ? `${id}: ${text}` : id}
                </span>
              )
            })}
          </Fact>
        )}
        {test.retries > 0 && <Fact label="Attempts">{test.retries + 1}</Fact>}
      </dl>

      {expected !== null && actual !== null && <AssertionDiff expected={expected} actual={actual} />}
      {test.error && (
        // Without two sides to compare, the message itself is the explanation.
        <Disclosure title="Full error" defaultOpen={expected === null || actual === null}>
          <pre className="max-h-96 overflow-auto whitespace-pre-wrap break-words font-mono text-code text-foreground">{test.error}</pre>
        </Disclosure>
      )}

      {test.steps.length > 0 && (
        <Section title="Steps">
          <ol className="list-decimal pl-5 text-ui text-foreground">
            {test.steps.map((step, index) => (
              <li key={index}>{step}</li>
            ))}
          </ol>
        </Section>
      )}

      <Section title="Evidence">
        <EvidenceList ticketId={ticketId} evidence={evidence} />
      </Section>

      {history.length > 1 && (
        <Section title="Last runs">
          <ol className="flex flex-col gap-1 text-ui">
            {history.map((h) => {
              const status = CASE_STATUS[h.status]
              return (
                <li key={h.caseId} className="flex flex-wrap items-center gap-x-2">
                  <status.icon aria-hidden="true" className={`size-4 shrink-0 ${status.tone}`} />
                  <span className="text-foreground">
                    Run #{h.runNumber} · {status.label}
                  </span>
                  <span className="text-meta text-muted-foreground">
                    {formatDuration(h.durationMs)} · {relativeTime(h.startedAt)}
                  </span>
                </li>
              )
            })}
          </ol>
        </Section>
      )}

      <CodeActions ticketId={ticketId} caseId={caseId} hasFile={test.file !== null} onRunAgain={onRunAgain} onFix={onFix} busy={busy} />
    </div>
  )
}

function Fact({ label, mono = false, children }: { label: string; mono?: boolean; children: ReactNode }) {
  return (
    <>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className={`min-w-0 break-words text-foreground ${mono ? 'font-mono text-code' : ''}`}>{children}</dd>
    </>
  )
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section aria-label={title} className="flex flex-col gap-1.5">
      <h4 className="text-meta font-semibold text-muted-foreground">{title}</h4>
      {children}
    </section>
  )
}

interface CodeActionsProps extends Pick<Props, 'ticketId' | 'caseId' | 'onRunAgain' | 'onFix' | 'busy'> {
  hasFile: boolean
}

function CodeActions({ ticketId, caseId, hasFile, onRunAgain, onFix, busy }: CodeActionsProps) {
  const [code, setCode] = useState<TestCode | null>(null)
  const [open, setOpen] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const toggle = async () => {
    if (open) {
      setOpen(false)
      return
    }

    setOpen(true)
    setError(null)

    try {
      setCode(await getTestCode(ticketId, caseId))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not load the code.'))
    }
  }

  return (
    <div className="flex flex-col gap-2">
      <div className="flex flex-wrap gap-2">
        {onFix && (
          <Button variant="primary" onClick={onFix} disabled={busy} title="The AI fixes the code for all failed tests of this run">
            <Sparkles aria-hidden="true" className="size-4" />
            Fix with AI
          </Button>
        )}
        <Button onClick={() => onRunAgain?.()} disabled={!onRunAgain || busy} title={onRunAgain ? 'Runs all tests of this ticket' : 'Tests cannot run in this step.'}>
          <RotateCcw aria-hidden="true" className="size-4" />
          Run again
        </Button>
        {hasFile && (
          <Button aria-expanded={open} onClick={() => void toggle()}>
            <Code2 aria-hidden="true" className="size-4" />
            {open ? 'Hide code' : 'View code'}
          </Button>
        )}
      </div>
      {open && error && (
        <p role="alert" className="text-ui text-danger">
          {error}
        </p>
      )}
      {open && code && !error && (
        <figure className="overflow-hidden rounded-card border border-border">
          <figcaption className="border-b border-border bg-surface px-3 py-1 font-mono text-code text-muted-foreground">{code.file}</figcaption>
          <div className="overflow-x-auto py-1 font-mono text-code text-foreground">
            {code.text.split('\n').map((text, index) => {
              const number = code.firstLine + index
              const isTarget = number === code.line
              return (
                <div key={number} aria-current={isTarget ? 'location' : undefined} className={`flex whitespace-pre px-3 ${isTarget ? 'bg-diff-del-bg' : ''}`}>
                  <span className="w-12 shrink-0 select-none text-muted-foreground">{number}</span>
                  <span>{text}</span>
                </div>
              )
            })}
          </div>
        </figure>
      )}
    </div>
  )
}
