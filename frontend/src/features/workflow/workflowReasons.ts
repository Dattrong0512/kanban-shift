import type { Workflow, WorkflowReason } from './workflowApi'

/** Concise one-sentence explanations for workflow attention states (text-reduction rule). */
export const REASON_TEXT: Record<WorkflowReason, string> = {
  authExpired: 'Your sign-in expired. Sign in again, then retry this step.',
  branch_changed: 'Check out the ticket branch in this workspace, then retry the step.',
  hookFailed: 'A workflow hook failed. Check the hook settings and retry.',
  confirmAc: 'Confirm the acceptance criteria to continue to planning.',
  manualChanges: 'Files changed outside an agent step; run tests when ready or ask the agent to change code.',
  invalidStructuredOutput: 'The agent returned invalid structured output twice.',
  retryBudgetExhausted: 'The retry limit for this revision was reached; request a code or scope change to start a new revision.',
  stepFailed: 'The step failed.',
  providerUnavailable: 'The agent is unavailable; check Settings → Providers.',
  rateLimited: 'The provider usage limit was reached; retry after the limit resets.',
  providerPolicy: 'The provider refused this account; check its policy or select an API key profile in Settings → Providers.',
  ticketBusy: 'Another agent session or terminal is active on this ticket; stop or hand it back, then retry.',
  noVerificationCommands: 'No approved verification commands. Add or approve one in Settings → AI agent → Verification, then retry.',
  verificationError: 'A verification command failed to start or timed out.',
  verificationStale: 'Files changed while tests ran; run them again.',
  testsFailed: 'Required verification commands failed.',
  testEvidenceStale: 'Test results are out of date for this workspace; run tests again.',
  reviewInvalid: 'Files changed while the review ran; retry the review.',
  reviewerFailed: 'One reviewer failed; retry runs only the missing reviews.',
  reviewQuestion: 'The review raised a question only you can answer.',
  ticketChanged: 'The Jira requirement changed; review the updates, then continue.',
  cancelled: 'The step was stopped.',
  appRestarted: 'KanbanShift closed while this step was running.',
  approveImplementation: 'Read the plan, then approve it or request changes.',
  testProtection: 'Existing tests changed. Read the changes in the Verification tab, then decide.',
  testOutdated: 'A test expects the old behavior. Decide in the Verification tab: update the test or fix the code.',
  testCauseUnknown: 'It is not clear why the tests failed. Decide in the Verification tab what to do.',
  testEnvironment: 'This computer is not ready for the tests. Fix the problem, then run them again.',
  formalRunning: 'Code review passed. Z3 checks the rules.',
  pausedForChat: 'The chat took over the workspace. Resume the workflow in the chat when you are done.',
  formalDecision: 'Code review passed. Formal verification needs your decision.',
}

const RECOVERY_TEXT: Partial<Record<WorkflowReason, string>> = {
  invalidStructuredOutput: 'Retry the step to request a fresh reply. If it fails again, choose another model for this step and retry.',
  stepFailed: 'Check the failed attempt in Logs. Fix the reported issue, then retry.',
  verificationError: 'Open Verification to see which command failed, then retry after fixing it.',
  cancelled: 'Retry when you are ready to run this step again.',
  appRestarted: 'Retry to restart this step.',
}

export function workflowRecovery(reason: WorkflowReason | null): string | undefined {
  return reason ? RECOVERY_TEXT[reason] : undefined
}

const TEST_REASONS: readonly WorkflowReason[] = ['testProtection', 'testOutdated', 'testCauseUnknown', 'testsFailed', 'testEnvironment']

/** The user decides these in the Verification tab, where the failed tests and the changes are. */
export function isTestDecision(workflow: Pick<Workflow, 'column' | 'reason'> | null): boolean {
  return workflow?.column === 'testing' && workflow.reason !== null && TEST_REASONS.includes(workflow.reason)
}
