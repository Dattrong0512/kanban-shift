import { api } from '../../lib/api'
import { formatProviderScope, formatStepScope } from '../../lib/agentLabels'

export type MemoryState = 'candidate' | 'verified' | 'archived'

export interface MemorySource {
  ticketId: string
  version: number
  runId: string
  revision: number
  step?: string | null
  evidence: string
  files: string[]
}

export interface MemoryEntry {
  id: string
  body: string
  kind: string
  state: MemoryState
  revision: number
  updatedAt: number
  sources: string
  ticketId?: string | null
  ticketKey?: string | null
  ticketTitle?: string | null
  workflowStep?: string | null
  fileCount?: number
  recallCount?: number
  lastRecalledTicketId?: string | null
  lastRecalledTicketKey?: string | null
  lastRecalledAt?: number | null
}

export interface MemoryPage {
  items: MemoryEntry[]
  totalCount: number
  pendingCount: number
  verifiedCount: number
  archivedCount: number
  limit: number
  offset: number
}

export interface MemoryListParams {
  q?: string
  states?: MemoryState[]
  kind?: string
  step?: string
  limit?: number
  offset?: number
}

export interface MemoryMutationRequest {
  action: 'add' | 'edit' | 'verify' | 'archive' | 'merge' | 'delete'
  id?: string
  revision: number
  body?: string
  targetId?: string
  targetRevision?: number
  ticketId?: string | null
  workflowStep?: string | null
  evidence?: string | null
  kind?: string | null
}

export type MemoryChangeRequest = MemoryMutationRequest

export interface ConversationIndexingStatus {
  enabled: boolean
  conversationCount: number
  turnCount: number
}

export interface SnippetHighlight {
  start: number
  length: number
}

export interface ConversationMatch {
  conversationId: string
  source: 'terminal' | 'workflow'
  provider: string
  cliSessionId: string | null
  ticketId: string | null
  ticketKey: string | null
  ticketTitle: string | null
  workflowStep: string | null
  startedAt: number
  updatedAt: number
  transcriptMissing: boolean
  turnCount: number
  matchedTurnSeq: number | null
  matchedRole: string | null
  matchedAt: number | null
  snippet: string
  highlights: SnippetHighlight[]
}

export interface ConversationTicketGroup {
  ticketId: string | null
  ticketKey: string | null
  ticketTitle: string | null
  latestUpdatedAt: number
  matchCount: number
  conversations: ConversationMatch[]
}

export interface ConversationSearchResponse {
  groups: ConversationTicketGroup[]
  totalConversations: number
  limit: number
  offset: number
  indexingEnabled: boolean
}

export interface ConversationTurn {
  id: string
  seq: number
  role: 'user' | 'assistant' | 'tool'
  at: number
  text: string
}

export interface ConversationDetail {
  id: string
  projectId: string
  source: 'terminal' | 'workflow'
  provider: string
  cliSessionId: string | null
  ticketId: string | null
  ticketKey: string | null
  ticketTitle: string | null
  workflowStep: string | null
  startedAt: number
  updatedAt: number
  transcriptMissing: boolean
  canResume: boolean
  turns: ConversationTurn[]
}

export interface ConversationSearchParams {
  q?: string
  provider?: string
  step?: string
  days?: number
  limit?: number
  offset?: number
}

export function listMemoryPage(projectId: string, params: MemoryListParams = {}, signal?: AbortSignal): Promise<MemoryPage> {
  const query = new URLSearchParams()

  if (params.q && params.q.trim().length > 0) {
    query.set('q', params.q.trim())
  }

  if (params.states && params.states.length > 0) {
    query.set('state', params.states.join(','))
  }

  if (params.kind && params.kind.trim().length > 0) {
    query.set('kind', params.kind.trim())
  }

  if (params.step && params.step.trim().length > 0) {
    query.set('step', params.step.trim())
  }

  if (params.limit !== undefined) {
    query.set('limit', String(params.limit))
  }

  if (params.offset !== undefined) {
    query.set('offset', String(params.offset))
  }

  const suffix = query.toString()
  const path = `/api/projects/${encodeURIComponent(projectId)}/memory${suffix ? `?${suffix}` : ''}`
  return api<MemoryPage>(path, { signal })
}

export function mutateMemory(projectId: string, body: MemoryMutationRequest): Promise<void> {
  return api<void>(`/api/projects/${encodeURIComponent(projectId)}/memory`, {
    method: 'POST',
    body,
  })
}

export function findRelatedMemory(projectId: string, id: string, revision: number): Promise<MemoryEntry[]> {
  return api<MemoryEntry[]>(
    `/api/projects/${encodeURIComponent(projectId)}/memory/${encodeURIComponent(id)}/related?revision=${encodeURIComponent(String(revision))}`,
  )
}

export function getConversationIndexing(projectId: string, signal?: AbortSignal): Promise<ConversationIndexingStatus> {
  return api<ConversationIndexingStatus>(`/api/projects/${encodeURIComponent(projectId)}/memory/conversation-indexing`, { signal })
}

export function setConversationIndexing(projectId: string, enabled: boolean): Promise<ConversationIndexingStatus> {
  return api<ConversationIndexingStatus>(`/api/projects/${encodeURIComponent(projectId)}/memory/conversation-indexing`, {
    method: 'PUT',
    body: { enabled },
  })
}

export function clearConversationIndex(projectId: string): Promise<void> {
  return api<void>(`/api/projects/${encodeURIComponent(projectId)}/conversations`, {
    method: 'DELETE',
  })
}

export function searchConversations(
  projectId: string,
  params: ConversationSearchParams = {},
  signal?: AbortSignal,
): Promise<ConversationSearchResponse> {
  const query = new URLSearchParams()

  if (params.q && params.q.trim().length > 0) {
    query.set('q', params.q.trim())
  }

  if (params.provider && params.provider.trim().length > 0) {
    query.set('provider', params.provider.trim())
  }

  if (params.step && params.step.trim().length > 0) {
    query.set('step', params.step.trim())
  }

  if (params.days !== undefined && params.days > 0) {
    query.set('days', String(params.days))
  }

  if (params.limit !== undefined) {
    query.set('limit', String(params.limit))
  }

  if (params.offset !== undefined) {
    query.set('offset', String(params.offset))
  }

  const suffix = query.toString()
  const path = `/api/projects/${encodeURIComponent(projectId)}/conversations${suffix ? `?${suffix}` : ''}`
  return api<ConversationSearchResponse>(path, { signal })
}

export function getConversationDetail(projectId: string, conversationId: string, signal?: AbortSignal): Promise<ConversationDetail> {
  return api<ConversationDetail>(
    `/api/projects/${encodeURIComponent(projectId)}/conversations/${encodeURIComponent(conversationId)}`,
    { signal },
  )
}

export function parseMemorySources(sourcesJson: string): MemorySource[] {
  if (!sourcesJson) {
    return []
  }

  try {
    const parsed = JSON.parse(sourcesJson) as unknown
    return Array.isArray(parsed) ? (parsed as MemorySource[]) : []
  } catch {
    return []
  }
}

export function formatConversationMarkdown(detail: ConversationDetail): string {
  const titleParts: string[] = []

  if (detail.ticketKey) {
    titleParts.push(detail.ticketKey)
  }

  if (detail.ticketTitle) {
    titleParts.push(detail.ticketTitle)
  }

  const heading = titleParts.length > 0 ? `# ${titleParts.join(' — ')}` : '# Agent conversation'
  const metaParts = [
    formatProviderScope(detail.provider),
    detail.workflowStep ? formatStepScope(detail.workflowStep) : detail.source === 'terminal' ? 'Terminal' : 'Workflow',
    new Date(detail.startedAt).toISOString(),
  ]
  const lines = [heading, '', `_${metaParts.join(' · ')}_`, '']

  for (const turn of detail.turns) {
    const roleLabel = turn.role === 'user' ? 'User' : turn.role === 'assistant' ? 'Assistant' : 'Tool'
    lines.push(`## ${roleLabel} (#${turn.seq})`)
    lines.push('')
    lines.push(turn.text)
    lines.push('')
  }

  return lines.join('\n').trimEnd() + '\n'
}
