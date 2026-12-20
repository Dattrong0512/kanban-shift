import { api } from '../../lib/api'

export const CONCURRENCY_BOUNDS = {
  minConcurrentAgents: 1,
  maxConcurrentAgents: 16,
  defaultConcurrentAgents: 3,
  minPerSubscription: 1,
  maxPerSubscription: 5,
  defaultPerSubscription: 3,
} as const

export interface ConcurrencyLimits {
  maxConcurrentAgents: number
  maxPerSubscription: number
  updatedAt: number | null
}

export interface UpdateConcurrencyLimitsInput {
  maxConcurrentAgents: number
  maxPerSubscription: number
}

export async function getConcurrencyLimits(): Promise<ConcurrencyLimits> {
  const data = await api<Partial<ConcurrencyLimits> | null>('/api/settings/concurrency')

  if (
    data &&
    !Array.isArray(data) &&
    typeof data.maxConcurrentAgents === 'number' &&
    typeof data.maxPerSubscription === 'number'
  ) {
    return {
      maxConcurrentAgents: data.maxConcurrentAgents,
      maxPerSubscription: data.maxPerSubscription,
      updatedAt: typeof data.updatedAt === 'number' ? data.updatedAt : null,
    }
  }

  return {
    maxConcurrentAgents: CONCURRENCY_BOUNDS.defaultConcurrentAgents,
    maxPerSubscription: CONCURRENCY_BOUNDS.defaultPerSubscription,
    updatedAt: null,
  }
}

export function updateConcurrencyLimits(body: UpdateConcurrencyLimitsInput): Promise<ConcurrencyLimits> {
  return api<ConcurrencyLimits>('/api/settings/concurrency', {
    method: 'PUT',
    body,
  })
}
