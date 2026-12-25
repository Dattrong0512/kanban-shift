import {
  AlertTriangle,
  Ban,
  CheckCircle2,
  CircleHelp,
  Clock,
  Loader2,
  MinusCircle,
  PauseCircle,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import type { ChipTone } from '../../shared/ui'
import type { TestResult, Workflow } from '../workflow/workflowApi'
import type { FormalRun, FormalStateValue } from './formalApi'
import { runTotals } from './testFormat'

/** The short result of one kind of test. */
export interface LaneResult {
  label: string
  tone: ChipTone
  icon: LucideIcon
  /** True when a run could not finish or could not prove all checked items. Never treated as passed. */
  inconclusive?: boolean
}

export const NOT_RUN: LaneResult = { label: 'Not run', tone: 'neutral', icon: Clock }
export const SETUP_REQUIRED: LaneResult = { label: 'Setup required', tone: 'warning', icon: AlertTriangle }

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
      return { label: 'Blocked', tone: 'warning', icon: AlertTriangle, inconclusive: true }
    case 'stale':
      return { label: 'Out of date', tone: 'warning', icon: MinusCircle, inconclusive: true }
    default:
      return { label: 'Stopped', tone: 'neutral', icon: Ban, inconclusive: true }
  }
}

export const FORMAL_STATE_META: Record<FormalStateValue, LaneResult> = {
  missing: { label: 'Not checked', tone: 'neutral', icon: Clock },
  running: { label: 'Checking rules', tone: 'running', icon: Loader2 },
  passed: { label: 'Rules hold', tone: 'success', icon: CheckCircle2 },
  counterexample: { label: 'Counterexample', tone: 'danger', icon: XCircle },
  unchecked: { label: 'Could not be checked', tone: 'warning', icon: AlertTriangle, inconclusive: true },
  noRules: { label: 'No rules to check', tone: 'neutral', icon: CircleHelp, inconclusive: true },
  waived: { label: 'Waived', tone: 'success', icon: CheckCircle2 },
}

/** "Rules hold" needs a finished run on the current code in which Z3 proved every rule. */
export function formalResult(run: FormalRun | null | undefined, state?: FormalStateValue): LaneResult {
  if (state === 'waived') {
    return FORMAL_STATE_META.waived
  }

  if (!run) {
    return state ? FORMAL_STATE_META[state] : NOT_RUN
  }

  if (run.status === 'running') {
    return { label: PHASES[run.phase], tone: 'running', icon: Loader2 }
  }

  if (run.status === 'cancelled') {
    return { label: 'Cancelled', tone: 'neutral', icon: Ban, inconclusive: true }
  }

  if (run.status === 'interrupted') {
    return { label: 'Interrupted', tone: 'warning', icon: PauseCircle, inconclusive: true }
  }

  if (run.status === 'failed') {
    return { label: 'Could not be checked', tone: 'warning', icon: AlertTriangle, inconclusive: true }
  }

  if (run.stale) {
    return { label: 'Out of date', tone: 'warning', icon: MinusCircle, inconclusive: true }
  }

  const broken = run.checks.filter((c) => c.result === 'violated').length

  if (broken > 0) {
    return { label: broken === 1 ? '1 rule can break' : `${broken} rules can break`, tone: 'danger', icon: XCircle }
  }

  if (run.checks.length === 0) {
    return { label: 'No rules to check', tone: 'neutral', icon: CircleHelp, inconclusive: true }
  }

  const proven = run.checks.filter((c) => c.result === 'holds').length

  if (proven === 0) {
    return { label: 'Could not be checked', tone: 'warning', icon: CircleHelp, inconclusive: true }
  }

  return proven < run.checks.length
    ? { label: `${proven} of ${run.checks.length} rules hold`, tone: 'warning', icon: CircleHelp, inconclusive: true }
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

  const unrun = lanes.filter((l) => l === NOT_RUN || l === SETUP_REQUIRED).length

  if (unrun === lanes.length) {
    return 'Nothing has run yet.'
  }

  return unrun > 0 && lanes.every((l) => l === NOT_RUN || l === SETUP_REQUIRED || l.tone === 'success')
    ? `No problem found so far. ${unrun} not run.`
    : 'Some results are incomplete.'
}

export type OverallStatus = 'notStarted' | 'running' | 'passed' | 'failed' | 'needsAttention'

export interface OverallBadge {
  status: OverallStatus
  label: string
  tone: ChipTone
  icon: LucideIcon
}

const TESTING_ATTENTION_REASONS = new Set([
  'testProtection',
  'testOutdated',
  'testCauseUnknown',
  'testEnvironment',
  'verificationError',
  'noVerificationCommands',
  'testsFailed',
  'testEvidenceStale',
  'verificationStale',
])

/**
 * Single overall Verification badge.
 * "Could not be checked" or incomplete runs always show "Needs attention", never "Passed".
 */
export function verificationOverall(args: {
  tests: LaneResult
  formal: LaneResult
  browser: LaneResult
  workflow?: Workflow | null
}): OverallBadge {
  const { tests, formal, browser, workflow } = args
  const lanes = [tests, formal, browser]

  if (lanes.some((lane) => lane.tone === 'running')) {
    return { status: 'running', label: 'Running', tone: 'running', icon: Loader2 }
  }

  if (lanes.some((lane) => lane.tone === 'danger')) {
    return { status: 'failed', label: 'Failed', tone: 'danger', icon: XCircle }
  }

  const waitingInTesting =
    workflow?.column === 'testing' &&
    (workflow.substate === 'awaitingUser' || workflow.substate === 'blocked') &&
    workflow.reason !== null &&
    TESTING_ATTENTION_REASONS.has(workflow.reason)

  if (waitingInTesting) {
    return { status: 'needsAttention', label: 'Needs attention', tone: 'warning', icon: AlertTriangle }
  }

  // Optional Browser QA "Setup required" before anything runs does not turn "Not started" into "Needs attention".
  const ranLanes = lanes.filter((lane) => lane !== NOT_RUN && lane !== SETUP_REQUIRED)

  if (ranLanes.length === 0) {
    return { status: 'notStarted', label: 'Not started', tone: 'neutral', icon: Clock }
  }

  if (ranLanes.some((lane) => lane.inconclusive || lane.tone !== 'success')) {
    return { status: 'needsAttention', label: 'Needs attention', tone: 'warning', icon: AlertTriangle }
  }

  // Automated tests are required; optional checks passing without automated tests still need attention.
  if (tests.tone !== 'success') {
    return { status: 'needsAttention', label: 'Needs attention', tone: 'warning', icon: AlertTriangle }
  }

  return { status: 'passed', label: 'Passed', tone: 'success', icon: CheckCircle2 }
}
