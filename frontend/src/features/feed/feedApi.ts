import { api } from '../../lib/api'

export type FeedItemKind =
  | 'started'
  | 'finished'
  | 'failed'
  | 'paused'
  | 'asleep'
  | 'message'
  | 'files'
  | 'test'
  | 'review'
  | 'git'

export interface FeedAgent {
  kind: string
  name: string
}

export interface FeedItem {
  id: string
  at: number
  ticketId: string
  ticketKey: string
  agent: FeedAgent | null
  kind: FeedItemKind
  text: string
}

export interface FeedResponse {
  items: FeedItem[]
  next: string | null
}

export type NeedsYouKind =
  | 'approval'
  | 'question'
  | 'decision'
  | 'testsFailed'
  | 'conflict'
  | 'ciFailed'
  | 'quota'
  | 'failed'

export interface NeedsYouItem {
  id: string
  since: number
  ticketId: string
  ticketKey: string
  kind: NeedsYouKind
  text: string
}

export interface NeedsYouResponse {
  items: NeedsYouItem[]
}

const agentsBase = (projectId: string) => `/api/projects/${encodeURIComponent(projectId)}/agents`

export const getAgentFeed = (
  projectId: string,
  options: { before?: string | null; limit?: number; signal?: AbortSignal } = {},
) => {
  const params = new URLSearchParams()

  if (options.before) {
    params.set('before', options.before)
  }

  if (options.limit !== undefined) {
    params.set('limit', String(options.limit))
  }

  const query = params.toString()
  return api<FeedResponse>(`${agentsBase(projectId)}/feed${query ? `?${query}` : ''}`, { signal: options.signal })
}

export const getNeedsYou = (projectId: string, signal?: AbortSignal) =>
  api<NeedsYouResponse>(`${agentsBase(projectId)}/needs-you`, { signal })
