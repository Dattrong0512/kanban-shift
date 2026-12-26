import { useCallback, useEffect, useRef, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import type { ProviderKind } from '../providers/providerApi'
import type { Workflow } from '../workflow/workflowApi'
import { cancelQa, getQa, runQa, type BrowserQa, type QaSelection } from './browserQaApi'
import { cancelFormal, getFormal, runFormal, saveFormalSettings, type FormalVerification } from './formalApi'

const FORMAL_EVENTS = ['FormalVerificationChanged'] as const
const QA_EVENTS = ['BrowserQaChanged'] as const

export interface FormalState {
  formal: FormalVerification | null
  error: string | null
  busy: boolean
  reload: () => Promise<void>
  start: () => Promise<void>
  cancel: () => Promise<void>
  setAutomatic: (automatic: boolean) => Promise<void>
}

export function useFormalState(
  projectId: string,
  ticketId: string,
  workflow: Workflow | null,
  realtime: Realtime | null,
  enabled = true,
): FormalState {
  const [formal, setFormal] = useState<FormalVerification | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const requestRef = useRef(0)

  const reload = useCallback(() => {
    if (!enabled) {
      return Promise.resolve()
    }

    const request = ++requestRef.current
    return getFormal(ticketId)
      .then((next) => {
        if (request === requestRef.current) {
          setFormal(next)
        }
      })
      .catch((e: unknown) => {
        if (request === requestRef.current) {
          setError(apiErrorMessage(e, 'Could not load formal verification.'))
        }
      })
  }, [ticketId, enabled])

  useEffect(() => {
    if (!enabled) {
      return
    }

    void reload()
  }, [reload, workflow, enabled])

  const onEvent = useCallback(
    (events?: EventEnvelope[]) => {
      if (!enabled) {
        return
      }

      if (!events || events.some((e) => e.ticketId === ticketId)) {
        void reload()
      }
    },
    [reload, ticketId, enabled],
  )
  useRealtimeEvents(enabled ? realtime : null, FORMAL_EVENTS, projectId, onEvent)

  const act = useCallback(async (action: () => Promise<FormalVerification>, fallback: string) => {
    setBusy(true)
    setError(null)

    try {
      const next = await action()
      requestRef.current += 1
      setFormal(next)
    } catch (e) {
      setError(apiErrorMessage(e, fallback))
    } finally {
      setBusy(false)
    }
  }, [])

  const start = useCallback(() => act(() => runFormal(ticketId), 'Could not start the check.'), [act, ticketId])
  const cancel = useCallback(() => act(() => cancelFormal(ticketId), 'Could not cancel the check.'), [act, ticketId])

  const setAutomatic = useCallback(
    async (automatic: boolean) => {
      setError(null)

      try {
        await saveFormalSettings(projectId, automatic)
        setFormal((old) => (old ? { ...old, automatic } : old))
      } catch (e) {
        setError(apiErrorMessage(e, 'Could not save this setting.'))
      }
    },
    [projectId],
  )

  return { formal, error, busy, reload, start, cancel, setAutomatic }
}

export interface BrowserQaState {
  qa: BrowserQa | null
  error: string | null
  busy: boolean
  reload: () => Promise<void>
  start: (body: { applications: QaSelection[]; instructions: string; provider?: ProviderKind }) => Promise<void>
  cancel: () => Promise<void>
}

export function useBrowserQaState(
  projectId: string,
  ticketId: string,
  realtime: Realtime | null,
  enabled = true,
): BrowserQaState {
  const [qa, setQa] = useState<BrowserQa | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const requestRef = useRef(0)

  const reload = useCallback(() => {
    if (!enabled) {
      return Promise.resolve()
    }

    const request = ++requestRef.current
    return getQa(ticketId)
      .then((next) => {
        if (request === requestRef.current) {
          setQa(next)
        }
      })
      .catch((e: unknown) => {
        if (request === requestRef.current) {
          setError(apiErrorMessage(e, 'Could not load browser QA.'))
        }
      })
  }, [ticketId, enabled])

  useEffect(() => {
    if (!enabled) {
      return
    }

    void reload()
  }, [reload, enabled])

  const onEvent = useCallback(
    (events?: EventEnvelope[]) => {
      if (!enabled) {
        return
      }

      if (!events || events.some((e) => e.ticketId === ticketId)) {
        void reload()
      }
    },
    [reload, ticketId, enabled],
  )
  useRealtimeEvents(enabled ? realtime : null, QA_EVENTS, projectId, onEvent)

  const act = useCallback(async (action: () => Promise<BrowserQa>, fallback: string) => {
    setBusy(true)
    setError(null)

    try {
      const next = await action()
      requestRef.current += 1
      setQa(next)
    } catch (e) {
      setError(apiErrorMessage(e, fallback))
    } finally {
      setBusy(false)
    }
  }, [])

  const start = useCallback(
    (body: { applications: QaSelection[]; instructions: string; provider?: ProviderKind }) =>
      act(() => runQa(ticketId, body), 'Could not start QA.'),
    [act, ticketId],
  )
  const cancel = useCallback(() => act(() => cancelQa(ticketId), 'Could not cancel QA.'), [act, ticketId])

  return { qa, error, busy, reload, start, cancel }
}
