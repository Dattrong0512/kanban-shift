import { useEffect, useMemo, useState } from 'react'
import { AppShell } from './AppShell'
import { SignInRequired } from './SignInRequired'
import { bootstrapAuth, logout, type AuthState } from '../lib/auth'
import { Realtime, useConnectionStatus, useSystemStatus } from '../lib/realtime'

export function App() {
  const [auth, setAuth] = useState<AuthState | 'loading' | 'error'>('loading')

  useEffect(() => {
    let cancelled = false
    bootstrapAuth()
      .then((s) => !cancelled && setAuth(s))
      .catch(() => !cancelled && setAuth('error'))
    return () => {
      cancelled = true
    }
  }, [])

  // One hub connection while signed in; constructing it has no side effects, start/stop happen in the effect.
  const rt = useMemo(() => (auth === 'authenticated' ? new Realtime() : null), [auth])
  useEffect(() => {
    if (!rt) return undefined
    void rt.start()
    return () => void rt.stop()
  }, [rt])

  const connection = useConnectionStatus(rt)
  const system = useSystemStatus(rt)

  if (auth === 'loading') return <div className="flex h-full items-center justify-center text-muted-foreground">Loading…</div>
  if (auth === 'error')
    return <div className="flex h-full items-center justify-center text-danger">Cannot reach the KanbanShift server.</div>
  if (auth === 'unauthenticated' || connection === 'unauthorized') return <SignInRequired />
  return (
    <AppShell
      connection={connection}
      system={system}
      onLogout={() => void logout().finally(() => setAuth('unauthenticated'))}
    />
  )
}
