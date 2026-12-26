import {
  CheckCircle2,
  FastForward,
  GitCommitHorizontal,
  HelpCircle,
  Play,
  RotateCcw,
  Upload,
  type LucideIcon,
} from 'lucide-react'
import { columnLabel, type Column, type Delivery, type Substate, type Workflow, type WorkflowAction } from './workflowApi'
import { isTestDecision } from './workflowReasons'

export type PrimaryActionId = 'start' | 'startPlan' | 'confirmAc' | 'approve' | 'answer' | 'continue' | 'runStep' | 'runTests' | 'retry' | 'commit' | 'push'

export interface PrimaryAction {
  id: PrimaryActionId
  label: string
  icon: LucideIcon
  disabledReason?: string
}

const ACTIONS: Record<Exclude<PrimaryActionId, 'runStep'>, PrimaryAction> = {
  start: { id: 'start', label: 'Start', icon: Play },
  startPlan: { id: 'startPlan', label: 'Start Plan', icon: FastForward },
  confirmAc: { id: 'confirmAc', label: 'Confirm AC', icon: CheckCircle2 },
  approve: { id: 'approve', label: 'Approve', icon: CheckCircle2 },
  answer: { id: 'answer', label: 'Go to questions', icon: HelpCircle },
  continue: { id: 'continue', label: 'Continue', icon: FastForward },
  runTests: { id: 'runTests', label: 'Run tests', icon: Play },
  retry: { id: 'retry', label: 'Retry', icon: RotateCcw },
  commit: { id: 'commit', label: 'Commit', icon: GitCommitHorizontal },
  push: { id: 'push', label: 'Push', icon: Upload },
}

interface Input {
  column: Column
  substate: Substate
  workflow: Workflow | null
  delivery: Delivery | null
  /** Backlog only: the Start form is already visible, so the header does not repeat Start. */
  startFormVisible: boolean
}

/**
 * The ONE contextual primary action of the sticky ticket header.
 * Done never offers "Commit 0 files": Commit needs uncommitted files, Push needs commits ahead.
 */
export function resolvePrimaryAction({ column, substate, workflow, delivery, startFormVisible }: Input): PrimaryAction | null {
  const can = (a: WorkflowAction) => !!workflow?.allowedActions.includes(a)

  if (column === 'backlog') {
    return startFormVisible ? null : ACTIONS.start
  }

  // The chat works in the workspace. Its bar has the way back.
  if (workflow?.reason === 'pausedForChat') {
    return null
  }

  if (substate === 'awaitingUser') {
    if (can('confirmAc')) {
      return ACTIONS.confirmAc
    }

    if (can('approveImplementation')) {
      return ACTIONS.approve
    }

    if (can('answer')) {
      return ACTIONS.answer
    }

    if (can('continue')) {
      return ACTIONS.continue
    }

    // Failed or changed tests need a decision in the Verification tab first; running the same code again changes nothing.
    if (can('runTests') && !isTestDecision(workflow)) {
      return ACTIONS.runTests
    }

    return null
  }

  if ((substate === 'blocked' || substate === 'interrupted') && can('retry')) {
    return ACTIONS.retry
  }

  if (column === 'testing' && can('runTests')) {
    return ACTIONS.runTests
  }

  if (column === 'explain' && can('startPlan')) {
    return ACTIONS.startPlan
  }

  if (workflow && substate === 'idle' && column !== 'done' && column !== 'testing') {
    const action: PrimaryAction = { id: 'runStep', label: `Run ${columnLabel(column)}`, icon: Play }
    if (!can('runStep')) {
      action.disabledReason = column === 'implement' && can('changeScope')
        ? 'Get the plan approved first.'
        : 'Confirm the acceptance criteria first.'
    }
    return action
  }

  if (column === 'done' && delivery && !delivery.stepRunning) {
    if (delivery.files.length > 0) {
      return ACTIONS.commit
    }

    if (delivery.commitsToPush > 0 && !delivery.pushProblem && delivery.pushCommand !== null) {
      return ACTIONS.push
    }
  }

  return null
}

/** Moves to the first unanswered review question. Its form has the button that sends the answers. */
export function focusFirstQuestion(formId: string) {
  const fields = Array.from(document.getElementById(formId)?.querySelectorAll<HTMLTextAreaElement>('textarea') ?? [])
  const target = fields.find((el) => !el.value.trim()) ?? fields[0]
  target?.focus()
}

/** Submits the acceptance criteria form rendered in the Overview. */
export function submitOverviewForm(formId: string) {
  const form = document.getElementById(formId) as HTMLFormElement | null

  form?.requestSubmit()
}
