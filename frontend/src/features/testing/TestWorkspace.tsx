import { useCallback, useMemo, useState } from 'react'
import { CircleDot, FlaskConical, Globe, Play, ShieldCheck, Sigma, Square } from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { Button, Chip } from '../../shared/ui'
import { useTicketWorkflow } from '../workflow/useTicketWorkflow'
import { workflowAction } from '../workflow/workflowApi'
import { AcceptancePanel } from './AcceptancePanel'
import { BrowserQaPanel } from './BrowserQaPanel'
import { CheckRow } from './CheckRow'
import {
  dismissEvidenceSetup,
  EvidenceSetupDialog,
  isEvidenceSetupDismissed,
  isEvidenceSetupSkipped,
  skipEvidenceSetup,
} from './EvidenceSetupDialog'
import { FormalPanel } from './FormalPanel'
import { qaResult } from './QaRunReport'
import { RunHistoryPanel } from './RunHistoryPanel'
import { runTotals } from './testFormat'
import { TestingSummary } from './TestingSummary'
import { formalResult, NOT_RUN, SETUP_REQUIRED, testsResult } from './testLanes'
import { rerunAction, TestReport } from './TestReport'
import { TestTriagePanel } from './TestTriagePanel'
import { useBrowserQaState, useFormalState } from './verificationState'
import { VerificationSettingsDialog } from './VerificationSettingsDialog'

type CheckKey = 'tests' | 'formal' | 'browser'

interface Props {
  projectId: string
  ticketId: string
  realtime: Realtime | null
  onOpenQaSettings?: () => void
  onOpenVerificationSettings?: () => void
}

/** The Verification tab: summary tiles, expandable checks, acceptance criteria, run history and setup prompt. */
export function TestWorkspace({ projectId, ticketId, realtime, onOpenQaSettings, onOpenVerificationSettings }: Props) {
  const ticket = useTicketWorkflow(projectId, ticketId, realtime)
  const formalState = useFormalState(projectId, ticketId, ticket.workflow, realtime)
  const qaState = useBrowserQaState(projectId, ticketId, realtime)

  const [openChecks, setOpenChecks] = useState<ReadonlySet<CheckKey>>(() => new Set<CheckKey>(['tests']))
  const [selectedTestRunId, setSelectedTestRunId] = useState<string | null>(null)
  const [acCounts, setAcCounts] = useState<{ verified: number; total: number } | null>(null)
  const [setupClosed, setSetupClosed] = useState(false)
  const [settingsOpen, setSettingsOpen] = useState(false)

  const workflow = ticket.workflow
  const formalRun = formalState.formal?.run ?? null
  const qa = qaState.qa
  const qaRun = qa?.run ?? null
  const needsQaSetup = qa !== null && Array.isArray(qa.applications) && qa.applications.length === 0
  const solverCases =
    formalRun?.status === 'completed' && !formalRun.stale ? formalRun.checks.filter((c) => c.result === 'violated').length : 0

  const latestTestRun = workflow?.tests[0]
  const latestTotals = useMemo(() => (latestTestRun ? runTotals(latestTestRun) : null), [latestTestRun])
  const testsLane = testsResult(latestTestRun)
  const formalLane = formalResult(formalRun, formalState.formal?.state)
  const browserLane = needsQaSetup ? SETUP_REQUIRED : qaRun ? qaResult(qaRun) : NOT_RUN

  const fallbackAcTotal = workflow?.acceptanceCriteria?.items.length ?? 0
  const acVerified = acCounts?.verified ?? 0
  const acTotal = acCounts?.total ?? fallbackAcTotal

  const testAction = workflow ? rerunAction(workflow) : null
  const testsRunning = latestTestRun?.status === 'running'
  const canCancelTests = Boolean(testsRunning && workflow?.allowedActions.includes('cancel'))

  const toggleCheck = useCallback((key: CheckKey) => {
    setOpenChecks((prev) => {
      const next = new Set(prev)

      if (!next.delete(key)) {
        next.add(key)
      }

      return next
    })
  }, [])

  const openAndScroll = useCallback((key: CheckKey, elementId: string) => {
    setOpenChecks((prev) => (prev.has(key) ? prev : new Set(prev).add(key)))
    window.setTimeout(() => {
      document.getElementById(elementId)?.scrollIntoView({ block: 'start' })
    }, 0)
  }, [])

  const handleOpenTestRun = useCallback(
    (runId: string) => {
      setSelectedTestRunId(runId)
      openAndScroll('tests', 'test-lane-tests')
    },
    [openAndScroll],
  )

  const handleOpenFormal = useCallback(() => {
    openAndScroll('formal', 'test-lane-formal')
  }, [openAndScroll])

  const handleOpenQa = useCallback(() => {
    openAndScroll('browser', 'test-lane-browser')
  }, [openAndScroll])

  const handleOpenSettings = useCallback(() => {
    if (onOpenVerificationSettings) {
      onOpenVerificationSettings()
      return
    }

    if (onOpenQaSettings) {
      onOpenQaSettings()
      return
    }

    setSettingsOpen(true)
  }, [onOpenVerificationSettings, onOpenQaSettings])

  const handleCountsChange = useCallback((counts: { verified: number; total: number }) => {
    setAcCounts((prev) => (prev && prev.verified === counts.verified && prev.total === counts.total ? prev : counts))
  }, [])

  const inEvidenceStage = workflow?.column === 'testing' || workflow?.column === 'codeReview'
  const showEvidencePrompt =
    !setupClosed &&
    inEvidenceStage &&
    needsQaSetup &&
    !isEvidenceSetupDismissed(projectId) &&
    !isEvidenceSetupSkipped(projectId)

  const handleSkipEvidence = () => {
    skipEvidenceSetup(projectId)
    setSetupClosed(true)
  }

  const handleDontAskEvidence = () => {
    dismissEvidenceSetup(projectId)
    setSetupClosed(true)
  }

  const handleEvidenceSaved = () => {
    setSetupClosed(true)
    void qaState.reload()
  }

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-5 overflow-y-auto p-4">
      <TestingSummary
        tests={testsLane}
        formal={formalLane}
        browser={browserLane}
        workflow={workflow}
        passedCount={latestTotals?.passed ?? 0}
        failedCount={latestTotals?.failed ?? 0}
        acVerified={acVerified}
        acTotal={acTotal}
        onOpenSettings={handleOpenSettings}
      />

      <TestTriagePanel projectId={projectId} ticketId={ticketId} ticket={ticket} />

      <hr className="border-border" />

      <section aria-label="Checks" className="flex flex-col gap-3">
        <h2 className="text-title font-semibold text-foreground">Checks</h2>

        <CheckRow
          id="test-lane-tests"
          icon={FlaskConical}
          title="Automated Tests"
          subtitle="Unit · Integration · E2E"
          status={testsLane}
          open={openChecks.has('tests')}
          onToggle={() => toggleCheck('tests')}
          footer={
            <>
              <Chip tone="primary" icon={ShieldCheck} className="border-primary/20 bg-tint-blue/80">
                Required
              </Chip>
              <div className="flex flex-wrap items-center gap-2">
                {canCancelTests && (
                  <Button
                    variant="secondary"
                    disabled={ticket.busy}
                    onClick={() => void ticket.run(() => workflowAction(ticketId, 'cancel'))}
                  >
                    <Square aria-hidden="true" className="size-4" />
                    Cancel
                  </Button>
                )}
                <Button
                  variant="primary"
                  disabled={!testAction || ticket.busy}
                  title={testAction ? undefined : 'Tests cannot run in this step.'}
                  onClick={() => {
                    if (!testAction) {
                      return
                    }

                    setSelectedTestRunId(null)
                    void ticket.run(() => workflowAction(ticketId, testAction))
                  }}
                >
                  <Play aria-hidden="true" className="size-4" />
                  Run tests
                </Button>
              </div>
            </>
          }
        >
          <TestReport
            projectId={projectId}
            ticketId={ticketId}
            ticket={ticket}
            selectedRunId={selectedTestRunId}
            onSelectRunId={setSelectedTestRunId}
            embedded
          />
        </CheckRow>

        <CheckRow
          id="test-lane-formal"
          icon={Sigma}
          title="Formal Verification"
          subtitle="Business rules · Z3 solver"
          badge={{ label: 'Required', tone: 'primary', icon: ShieldCheck, className: 'border-primary/20 bg-tint-blue/80' }}
          status={formalLane}
          open={openChecks.has('formal')}
          onToggle={() => toggleCheck('formal')}
        >
          <FormalPanel
            projectId={projectId}
            ticketId={ticketId}
            ticket={ticket}
            realtime={realtime}
            state={formalState}
          />
        </CheckRow>

        <CheckRow
          id="test-lane-browser"
          icon={Globe}
          title="Browser QA"
          subtitle="User behavior · Playwright"
          badge={{ label: 'Optional', tone: 'neutral', icon: CircleDot }}
          status={browserLane}
          statusClassName={needsQaSetup ? 'border-warning/30 bg-tint-amber/80' : undefined}
          open={openChecks.has('browser')}
          onToggle={() => toggleCheck('browser')}
        >
          <BrowserQaPanel
            projectId={projectId}
            ticketId={ticketId}
            ticket={ticket}
            realtime={realtime}
            solverCases={solverCases}
            state={qaState}
            onOpenSettings={onOpenQaSettings ?? (() => setSettingsOpen(true))}
          />
        </CheckRow>
      </section>

      <hr className="border-border" />

      <AcceptancePanel projectId={projectId} ticketId={ticketId} ticket={ticket} onCountsChange={handleCountsChange} />

      <hr className="border-border" />

      <RunHistoryPanel
        tests={workflow?.tests ?? []}
        formal={formalRun}
        qa={qaRun}
        onOpenTestRun={handleOpenTestRun}
        onOpenFormal={handleOpenFormal}
        onOpenQa={handleOpenQa}
      />

      <EvidenceSetupDialog
        projectId={projectId}
        open={showEvidencePrompt}
        onSkip={handleSkipEvidence}
        onDontAskAgain={handleDontAskEvidence}
        onApplicationSaved={handleEvidenceSaved}
      />

      {settingsOpen && (
        <VerificationSettingsDialog
          projectId={projectId}
          automaticFormal={formalState.formal?.automatic ?? null}
          formalError={formalState.error}
          onChangeAutomaticFormal={(next) => void formalState.setAutomatic(next)}
          onClose={() => {
            setSettingsOpen(false)
            void qaState.reload()
          }}
        />
      )}
    </div>
  )
}
