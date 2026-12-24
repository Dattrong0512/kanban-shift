import type { AcceptanceState, TestCase, Workflow } from '../workflow/workflowApi'

export interface AcceptanceRow {
  id: string
  text: string
  approach: string | null
  tests: TestCase[]
  /** passed: at least one related test passed on this code and none failed. */
  testState: 'passed' | 'failed' | 'none' | 'outdated'
  review: { status: 'met' | 'not_met' | 'unclear'; evidence: string } | null
  confirmation: 'current' | 'outdated' | 'none'
}

/** Test titles write the same criterion as AC-3, AC-03 or ac3. */
export function criterionKey(id: string): string {
  const match = /^\s*ac[\s_-]*0*(\d+)\s*$/i.exec(id)
  return match ? `AC-${match[1]}` : id.trim().toUpperCase()
}

function testState(tests: TestCase[], outdated: boolean): AcceptanceRow['testState'] {
  if (tests.some((test) => test.status === 'failed')) {
    return 'failed'
  }

  if (!tests.some((test) => test.status === 'passed' || test.status === 'flaky')) {
    return 'none'
  }

  return outdated ? 'outdated' : 'passed'
}

/** One row for each criterion of the ticket, from the latest finished run and the latest code review. */
export function acceptanceRows(workflow: Workflow, state: AcceptanceState | null): AcceptanceRow[] {
  const run = workflow.tests.find((test) => test.status !== 'running')
  const review = workflow.reviews.find((r) => r.kind === 'code' && r.effective !== 'stale' && r.effective !== 'invalid')
  const outdated = run?.status === 'stale' || (!!state?.fingerprint && !!run?.fingerprintEnd && state.fingerprint !== run.fingerprintEnd)

  return (workflow.acceptanceCriteria?.items ?? []).map((item) => {
    const key = criterionKey(item.key)
    const tests = (run?.cases ?? []).filter((test) => test.criterionIds.some((id) => criterionKey(id) === key))
    const confirmation = state?.confirmations.find((c) => criterionKey(c.criterionId) === key)
    const reviewed = review?.acceptanceCriteria.find((c) => criterionKey(c.criterionId) === key)
    return {
      id: item.key,
      text: item.text,
      approach: workflow.plan?.acMapping.find((m) => criterionKey(m.criterionId) === key)?.approach ?? null,
      tests,
      testState: testState(tests, outdated),
      review: reviewed ? { status: reviewed.status, evidence: reviewed.evidence } : null,
      confirmation: !confirmation ? 'none' : confirmation.current ? 'current' : 'outdated',
    }
  })
}
