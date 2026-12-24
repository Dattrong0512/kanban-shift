import { api } from '../../lib/api'
import type { TestCase, TestEvidence } from '../workflow/workflowApi'

/** A row of the test table. The long text of a test comes with its details. */
export type TestCaseRow = Pick<
  TestCase,
  'id' | 'title' | 'suite' | 'file' | 'line' | 'browser' | 'status' | 'regression' | 'durationMs' | 'retries' | 'criterionIds' | 'commandName'
>

export interface TestHistoryEntry {
  caseId: string
  resultId: string
  runNumber: number
  status: TestCase['status']
  durationMs: number
  startedAt: number
}

export interface TestCaseDetail {
  case: TestCase
  evidence: TestEvidence[]
  /** Newest first, starting with the shown run. */
  history: TestHistoryEntry[]
}

export interface TestCode {
  file: string
  firstLine: number
  line: number | null
  text: string
}

const base = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/workflow`

export const listTestCases = (ticketId: string, resultId: string, signal?: AbortSignal) =>
  api<TestCaseRow[]>(`${base(ticketId)}/tests/${encodeURIComponent(resultId)}/cases`, { signal })

export const getTestCase = (ticketId: string, caseId: string, signal?: AbortSignal) =>
  api<TestCaseDetail>(`${base(ticketId)}/test-cases/${encodeURIComponent(caseId)}`, { signal })

export const getTestCode = (ticketId: string, caseId: string) => api<TestCode>(`${base(ticketId)}/test-cases/${encodeURIComponent(caseId)}/code`)

export const evidenceUrl = (ticketId: string, evidenceId: string, download = false) =>
  `${base(ticketId)}/evidence/${encodeURIComponent(evidenceId)}${download ? '?download=true' : ''}`

export const reportUrl = (ticketId: string, format: 'md' | 'html', withJiraText: boolean) =>
  `${base(ticketId)}/verification-report?format=${format}&jira=${withJiraText}`
