import { api } from '../../lib/api'

export type CommentSide = 'old' | 'new'
export type CommentSource = 'user' | 'ai' | 'remote'
export type CommentState = 'open' | 'sent' | 'resolved'

export interface RemoteCommentRef {
  threadId: string
  url: string
  canResolve: boolean
}

export interface ReviewComment {
  id: string
  path: string
  side: CommentSide
  line: number
  endLine: number
  snippet: string
  body: string
  source: CommentSource
  author: string
  state: CommentState
  outdated: boolean
  currentLine: number | null
  createdAt: number
  sentAt: number | null
  remote?: RemoteCommentRef
}

export interface CreateCommentRequest {
  path: string
  side: CommentSide
  line: number
  endLine: number
  body: string
}

export interface UpdateCommentRequest {
  body?: string
  state?: CommentState
}

export interface SendCommentsResponse {
  outcome: 'sent' | 'queued' | 'needsDecision'
  count: number
}

const commentsBase = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/comments`

export const listComments = (ticketId: string, signal?: AbortSignal) =>
  api<{ comments: ReviewComment[] }>(commentsBase(ticketId), { signal })

export const createComment = (ticketId: string, body: CreateCommentRequest) =>
  api<ReviewComment>(commentsBase(ticketId), { method: 'POST', body })

export const updateComment = (ticketId: string, id: string, body: UpdateCommentRequest) =>
  api<ReviewComment>(`${commentsBase(ticketId)}/${encodeURIComponent(id)}`, { method: 'PATCH', body })

export const deleteComment = (ticketId: string, id: string) =>
  api<void>(`${commentsBase(ticketId)}/${encodeURIComponent(id)}`, { method: 'DELETE' })

export const sendComments = (ticketId: string, body: { ids?: string[]; note?: string } = {}) =>
  api<SendCommentsResponse>(`${commentsBase(ticketId)}/send`, { method: 'POST', body })
