import { useCallback } from 'react'
import { createStore, useStore } from '../../lib/store'

/**
 * The failed or flaky test that is open in the report, per ticket. The report writes it, and any other panel of the Test tab can read
 * it with `useSelectedTest`, for example to fix exactly this test.
 */
const selected = createStore<Readonly<Record<string, string | null>>>({})

export function setSelectedTest(ticketId: string, caseId: string | null) {
  selected.setState((prev) => ((prev[ticketId] ?? null) === caseId ? prev : { ...prev, [ticketId]: caseId }))
}

export function useSelectedTest(ticketId: string): string | null {
  return useStore(
    selected,
    useCallback((state) => state[ticketId] ?? null, [ticketId]),
  )
}
