import { api } from '../../../lib/api'
import type { AgentChoice, Column, Substate } from '../../workflow/workflowApi'

export const LEAD_CHAT_CHANGED_EVENT = 'WorkflowLeadChatChanged'

export type LeadMessageState = 'waiting' | 'answering' | 'answered' | 'failed' | 'interrupted'

export type LeadProposalKind = 'code' | 'scope'

export type LeadProposalState =
  | 'pending'
  | 'approved'
  | 'waitingSafePoint'
  | 'applied'
  | 'failed'
  | 'rejected'
  | 'expired'
  | 'stale'

export type LeadProposalAction = 'approve' | 'reject' | 'retry'

export interface LeadProposalBasisDto {
  projectId: string
  ticketId?: string
  ticketVersion?: number
  revision: number
  column?: string
  planVersion?: number | null
  planHash?: string | null
  stepRunId?: string | null
}

export interface LeadProposalEventDto {
  id?: string
  type: string
  actor?: string
  detail?: string | null
  at?: number
}

export interface LeadProposalDto {
  id: string
  messageId?: string
  ticketId?: string
  kind: LeadProposalKind
  summary: string
  instructions?: string
  impact: string
  unchanged: string
  handling: string
  basis: LeadProposalBasisDto
  contentHash: string
  state: LeadProposalState
  problem: string | null
  decidedBy?: string | null
  events: LeadProposalEventDto[]
  createdAt?: number
  expiresAt?: number
  decidedAt?: number | null
  appliedAt?: number | null
  appliedRevision?: number | null
}

export interface LeadChatWorkerDto {
  id: string
  role: string
  label: string
  status: string
  task: string | null
}

export interface LeadMessageDto {
  id: string
  text: string
  state: LeadMessageState
  answer: string | null
  problem: string | null
  proposalId: string | null
  lead: AgentChoice | null
  createdAt: number
  answeredAt: number | null
}

export interface LeadChatDto {
  ticketId: string
  lead: AgentChoice | null
  column: Column
  substate: Substate
  reason: string | null
  revision: number
  workers: LeadChatWorkerDto[]
  messages: LeadMessageDto[]
  proposals?: LeadProposalDto[]
}

const basePath = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/lead-chat`

export function isLeadChatDto(value: unknown, ticketId: string): value is LeadChatDto {
  if (!value || typeof value !== 'object') {
    return false
  }

  const candidate = value as Partial<LeadChatDto>
  return candidate.ticketId === ticketId && Array.isArray(candidate.messages) && Array.isArray(candidate.workers)
}

export function getLeadChat(ticketId: string, signal?: AbortSignal): Promise<LeadChatDto> {
  return api<LeadChatDto>(basePath(ticketId), { signal })
}

export function sendLeadChatMessage(ticketId: string, text: string, requestId: string): Promise<LeadChatDto> {
  return api<LeadChatDto>(`${basePath(ticketId)}/messages`, {
    method: 'POST',
    body: { text, requestId },
  })
}

export function retryLeadChatMessage(ticketId: string, messageId: string): Promise<LeadChatDto> {
  return api<LeadChatDto>(`${basePath(ticketId)}/messages/${encodeURIComponent(messageId)}/retry`, {
    method: 'POST',
    body: {},
  })
}

export function decideLeadProposal(
  ticketId: string,
  proposalId: string,
  action: LeadProposalAction,
  contentHash: string,
): Promise<unknown> {
  const hash = contentHash.trim()

  if (!hash) {
    return Promise.reject(new Error('Proposal content hash is missing.'))
  }

  return api<unknown>(`${basePath(ticketId)}/proposals/${encodeURIComponent(proposalId)}/${action}`, {
    method: 'POST',
    body: { contentHash: hash },
  })
}
