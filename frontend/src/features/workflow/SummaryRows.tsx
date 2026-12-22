import { useId, useState, type ReactNode } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  ChevronRight,
  FileText,
  HelpCircle,
  Loader2,
  MinusCircle,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Markdown } from '../../shared/ui/Markdown'
import { planStatusLabel, type ReviewResult, type StepRun, type Workflow } from './workflowApi'
import { PlanSection } from './PlanSection'
import { REVIEW_EFFECTIVE, REVIEW_NEEDS_ANSWER, ReviewRunList, TEST_STATUS, TestRunList } from './WorkflowResults'

export interface RowStatus {
  icon: LucideIcon
  label: string
  tone: string
  spin?: boolean
}

interface SummaryRowProps {
  title: string
  regionLabel: string
  status: RowStatus
  open: boolean
  onToggle: () => void
  children: ReactNode
}

function SummaryRow({ title, regionLabel, status, open, onToggle, children }: SummaryRowProps) {
  const buttonId = useId()
  const panelId = useId()
  const StatusIcon = status.icon

  return (
    <div className="rounded-card border border-border bg-card shadow-card">
      <button
        id={buttonId}
        type="button"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={onToggle}
        className="flex w-full cursor-pointer items-center gap-2 rounded-card px-3.5 py-2.5 text-left transition-colors duration-150 ease-out hover:bg-muted/60"
      >
        <ChevronRight
          aria-hidden="true"
          className={`size-4 shrink-0 text-muted-foreground transition-transform duration-150 ease-out ${open ? 'rotate-90' : ''}`}
        />
        <span className="text-[14px] font-medium text-foreground">{title}</span>
        <span className="ml-auto inline-flex items-center gap-1.5 text-[13px] font-medium text-foreground">
          <StatusIcon
            aria-hidden="true"
            className={`size-3.5 shrink-0 ${status.tone} ${status.spin ? 'animate-spin motion-reduce:animate-none' : ''}`}
          />
          <span>{status.label}</span>
        </span>
      </button>
      {open && (
        <div id={panelId} role="region" aria-label={regionLabel} className="border-t border-border px-3.5 py-3">
          {children}
        </div>
      )}
    </div>
  )
}

export function planRowStatus(workflow: Workflow | null): RowStatus {
  const planReviews = workflow?.reviews.filter((r) => r.kind === 'plan') ?? []
  const latestPlanReview = planReviews[0]

  if (workflow && (workflow.column === 'plan' || workflow.column === 'planReview') && workflow.substate === 'running') {
    return { icon: Loader2, label: 'Running', tone: 'text-running', spin: true }
  }

  if (latestPlanReview && latestPlanReview.questions.length > 0 && !latestPlanReview.answers) {
    return { icon: HelpCircle, label: 'Needs answer', tone: 'text-warning' }
  }

  if (workflow?.plan) {
    if (workflow.reason === 'approveImplementation') {
      return { icon: HelpCircle, label: 'Needs your approval', tone: 'text-warning' }
    }

    if (workflow.plan.status === 'approved') {
      return { icon: CheckCircle2, label: planStatusLabel(workflow.plan), tone: 'text-success' }
    }

    if (latestPlanReview && latestPlanReview.effective === 'rejected') {
      return { icon: XCircle, label: 'Changes requested', tone: 'text-danger' }
    }

    return { icon: FileText, label: 'Draft', tone: 'text-muted-foreground' }
  }

  if (latestPlanReview) {
    const eff = REVIEW_EFFECTIVE[latestPlanReview.effective]
    return { icon: eff.icon, label: eff.label, tone: eff.tone }
  }

  return { icon: MinusCircle, label: 'Not started', tone: 'text-muted-foreground' }
}

export function testsRowStatus(workflow: Workflow | null): RowStatus {
  if (workflow?.column === 'testing' && workflow.substate === 'running') {
    return { icon: Loader2, label: 'Running', tone: 'text-running', spin: true }
  }

  const latest = workflow?.tests[0]

  if (!latest) {
    if (workflow?.reason === 'noVerificationCommands') {
      return { icon: AlertTriangle, label: 'Blocked', tone: 'text-warning' }
    }

    return { icon: MinusCircle, label: 'Not run', tone: 'text-muted-foreground' }
  }

  const mapped = TEST_STATUS[latest.status]
  return { icon: mapped.icon, label: mapped.label, tone: mapped.tone, spin: latest.status === 'running' }
}

export function codeReviewRowStatus(workflow: Workflow | null): RowStatus {
  if (workflow?.column === 'codeReview' && workflow.substate === 'running') {
    return { icon: Loader2, label: 'Running', tone: 'text-running', spin: true }
  }

  const latest = workflow?.reviews.find((r) => r.kind === 'code')

  if (!latest) {
    return { icon: MinusCircle, label: 'Not run', tone: 'text-muted-foreground' }
  }

  if (latest.questions.length > 0 && !latest.answers) {
    return REVIEW_NEEDS_ANSWER
  }

  const eff = REVIEW_EFFECTIVE[latest.effective]
  return { icon: eff.icon, label: eff.label, tone: eff.tone }
}

interface Props {
  ticketId: string
  workflow: Workflow | null
  busy: boolean
  exportRequested?: number
  onSavePlan: (markdown: string) => Promise<boolean>
  onMarkFinding: (reviewId: string, findingId: string, resolved: boolean) => void
  onOpenReviewInTerminal?: (review: ReviewResult, step: StepRun) => void
  /** Inside the ticket workspace the plan, tests and code review have their own panes. */
  explainOnly?: boolean
}

/** Overview section 3: the three expandable summary rows (Plan · Tests · Code review). */
export function SummaryRows({
  ticketId,
  workflow,
  busy,
  exportRequested = 0,
  onSavePlan,
  onMarkFinding,
  onOpenReviewInTerminal,
  explainOnly = false,
}: Props) {
  const [explainToggle, setExplainToggle] = useState<{ id: string; open: boolean } | null>(null)
  const [planOpen, setPlanOpen] = useState(false)
  const [testsOpen, setTestsOpen] = useState(false)
  const [reviewOpen, setReviewOpen] = useState(false)
  const [confirmExport, setConfirmExport] = useState(false)
  const [seenExport, setSeenExport] = useState(exportRequested)

  // "Export plan" from the header menu expands the Plan row and opens the export confirmation (derived state, no effect).
  if (exportRequested !== seenExport) {
    setSeenExport(exportRequested)

    if (exportRequested > 0) {
      setPlanOpen(true)
      setConfirmExport(true)
    }
  }

  const explain = workflow?.explain ?? null
  const explainOpen = explainToggle?.id === explain?.id
    ? explainToggle?.open ?? false
    : workflow?.column === 'explain' && workflow.substate !== 'running'
  const planReviews = workflow?.reviews.filter((r) => r.kind === 'plan') ?? []
  const codeReviews = workflow?.reviews.filter((r) => r.kind === 'code') ?? []
  const explainStatus: RowStatus =
    workflow?.column === 'explain' && workflow.substate === 'running'
      ? { icon: Loader2, label: 'Running', tone: 'text-running', spin: true }
      : explain
        ? { icon: CheckCircle2, label: explain.questions.length > 0 ? `${explain.questions.length} ${explain.questions.length === 1 ? 'question' : 'questions'}` : 'Done', tone: explain.questions.length > 0 ? 'text-warning' : 'text-success' }
        : { icon: MinusCircle, label: 'Not started', tone: 'text-muted-foreground' }

  return (
    <section aria-label="Workflow results" className="flex flex-col gap-2">
      {explain && (
        <SummaryRow
          title="Explain"
          regionLabel="Explain summary"
          status={explainStatus}
          open={explainOpen}
          onToggle={() => setExplainToggle({ id: explain.id, open: !explainOpen })}
        >
          <div className="flex flex-col gap-3 text-[13px]">
            <section aria-label="Summary" className="flex flex-col gap-1">
              <h4 className="text-[12px] font-semibold text-muted-foreground">Summary</h4>
              <Markdown text={explain.summary} className="text-[13px]" />
            </section>
            {explain.questions.length > 0 && (
              <section aria-label="Open questions" className="flex flex-col gap-1 border-t border-border pt-2.5">
                <h4 className="text-[12px] font-semibold text-muted-foreground">Questions</h4>
                <ul className="list-disc space-y-1 pl-4 text-foreground">
                  {explain.questions.map((q) => (
                    <li key={q}>{q}</li>
                  ))}
                </ul>
              </section>
            )}
            {explain.notes.length > 0 && (!workflow?.acceptanceCriteria || workflow.acceptanceCriteria.items.length === 0) && (
              <section aria-label="Notes" className="flex flex-col gap-1 border-t border-border pt-2.5">
                <h4 className="text-[12px] font-semibold text-muted-foreground">Notes (not approved acceptance criteria)</h4>
                <ul className="list-disc space-y-1 pl-4 text-muted-foreground">
                  {explain.notes.map((n) => (
                    <li key={n}>{n}</li>
                  ))}
                </ul>
              </section>
            )}
          </div>
        </SummaryRow>
      )}

      {!explainOnly && (
        <>
      <SummaryRow
        title="Plan"
        regionLabel="Plan details"
        status={planRowStatus(workflow)}
        open={planOpen}
        onToggle={() => setPlanOpen((o) => !o)}
      >
        <div className="flex flex-col gap-3">
          {workflow?.plan ? (
            <PlanSection
              key={workflow.plan.id}
              ticketId={ticketId}
              plan={workflow.plan}
              canEdit={workflow.substate !== 'running'}
              busy={busy}
              confirmExport={confirmExport}
              onConfirmExportChange={setConfirmExport}
              onSave={onSavePlan}
            />
          ) : planReviews.length === 0 ? (
            <p className="text-[13px] text-muted-foreground">No plan generated yet.</p>
          ) : null}

          {planReviews.length > 0 && workflow && (
            <div className="flex flex-col gap-1.5">
              <h4 className="text-[13px] font-semibold text-muted-foreground">Plan reviews</h4>
              <ReviewRunList
                ticketId={ticketId}
                reviews={planReviews}
                steps={workflow.steps}
                busy={busy}
                onMark={onMarkFinding}
                onOpenReviewInTerminal={onOpenReviewInTerminal}
              />
            </div>
          )}
        </div>
      </SummaryRow>

      <SummaryRow
        title="Tests"
        regionLabel="Test results"
        status={testsRowStatus(workflow)}
        open={testsOpen}
        onToggle={() => setTestsOpen((o) => !o)}
      >
        <TestRunList tests={workflow?.tests ?? []} />
      </SummaryRow>

      <SummaryRow
        title="Code review"
        regionLabel="Code review results"
        status={codeReviewRowStatus(workflow)}
        open={reviewOpen}
        onToggle={() => setReviewOpen((o) => !o)}
      >
        <ReviewRunList
          ticketId={ticketId}
          reviews={codeReviews}
          steps={workflow?.steps ?? []}
          busy={busy}
          onMark={onMarkFinding}
          onOpenReviewInTerminal={onOpenReviewInTerminal}
          emptyText="No code review has run yet."
        />
      </SummaryRow>
        </>
      )}
    </section>
  )
}
