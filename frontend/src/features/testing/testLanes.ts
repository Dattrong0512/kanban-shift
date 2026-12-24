import { AlertTriangle, Ban, CheckCircle2, CircleHelp, Clock, Loader2, MinusCircle, PauseCircle, XCircle, type LucideIcon } from 'lucide-react'
import type { ChipTone } from '../../shared/ui'
import type { TestResult } from '../workflow/workflowApi'
import type { FormalRun } from './formalApi'
import { runTotals } from './testFormat'

/** The short result of one kind of test. */
export interface LaneResult {
  label: string
  tone: ChipTone
  icon: LucideIcon
}

export const NOT_RUN: LaneResult = { label: 'Not run', tone: 'neutral', icon: Clock }

const PHASES: Record<FormalRun['phase'], string> = {
  installing: 'Installing Z3',
  modelling: 'Reading the rules',
  solving: 'Checking the rules',
}

export function testsResult(run: TestResult | undefined): LaneResult {
  if (!run) {
    return NOT_RUN
  }

  const totals = runTotals(run)

  switch (run.status) {
    case 'running':
      return { label: 'Running', tone: 'running', icon: Loader2 }
    case 'passed':
      return { label: totals.total > 0 ? `${totals.passed} passed` : 'Passed', tone: 'success', icon: CheckCircle2 }
    case 'failed':
      return { label: totals.failed > 0 ? `${totals.failed} failed` : 'Failed', tone: 'danger', icon: XCircle }
    case 'blocked':
      return { label: 'Blocked', tone: 'warning', icon: AlertTriangle }
    case 'stale':
      return { label: 'Out of date', tone: 'warning', icon: MinusCircle }
    default:
      return { label: 'Stopped', tone: 'neutral', icon: Ban }
  }
}

/** "Rules hold" needs a finished run on the current code in which Z3 proved every rule. */
export function formalResult(run: FormalRun | null | undefined): LaneResult {
  if (!run) {
    return NOT_RUN
  }

  if (run.status === 'running') {
    return { label: PHASES[run.phase], tone: 'running', icon: Loader2 }
  }

  if (run.status === 'cancelled') {
    return { label: 'Cancelled', tone: 'neutral', icon: Ban }
  }

  if (run.status === 'interrupted') {
    return { label: 'Interrupted', tone: 'warning', icon: PauseCircle }
  }

  if (run.status === 'failed') {
    return { label: 'Did not finish', tone: 'warning', icon: AlertTriangle }
  }

  if (run.stale) {
    return { label: 'Out of date', tone: 'warning', icon: MinusCircle }
  }

  const broken = run.checks.filter((c) => c.result === 'violated').length

  if (broken > 0) {
    return { label: broken === 1 ? '1 rule can break' : `${broken} rules can break`, tone: 'danger', icon: XCircle }
  }

  if (run.checks.length === 0) {
    return { label: 'No rules to check', tone: 'neutral', icon: CircleHelp }
  }

  const proven = run.checks.filter((c) => c.result === 'holds').length
  return proven < run.checks.length
    ? { label: `${proven} of ${run.checks.length} rules hold`, tone: 'warning', icon: CircleHelp }
    : { label: proven === 1 ? '1 rule holds' : `All ${proven} rules hold`, tone: 'success', icon: CheckCircle2 }
}

/** One sentence about all kinds together. It never says more than the results do. */
export function overall(lanes: LaneResult[]): string {
  if (lanes.some((l) => l.tone === 'running')) {
    return 'Still running.'
  }

  const problems = lanes.filter((l) => l.tone === 'danger').length

  if (problems > 0) {
    return problems === 1 ? '1 kind of test found a problem.' : `${problems} kinds of test found problems.`
  }

  if (lanes.every((l) => l.tone === 'success')) {
    return 'No problem found.'
  }

  const notRun = lanes.filter((l) => l === NOT_RUN).length

  if (notRun === lanes.length) {
    return 'Nothing has run yet.'
  }

  return notRun > 0 && lanes.every((l) => l === NOT_RUN || l.tone === 'success')
    ? `No problem found so far. ${notRun} not run.`
    : 'Some results are incomplete.'
}
