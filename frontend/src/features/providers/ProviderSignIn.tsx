import { useState } from 'react'
import { LogIn } from 'lucide-react'
import { Button } from '../../components/Button'
import { openProviderLogin, refreshProvider, type ProviderKind, type ProviderStatus } from '../../lib/providers'
import { useTabReturnRefresh } from '../../lib/useTabReturnRefresh'

interface Props {
  kind: ProviderKind
  label?: string
  onSignedIn?: (status: ProviderStatus) => void
}

/** Launch the provider's own login console and check its status when the user returns. */
export function ProviderSignIn({ kind, label, onSignedIn }: Props) {
  const [busy, setBusy] = useState(false)
  const [waiting, setWaiting] = useState(false)
  const [error, setError] = useState(false)

  const login = async () => {
    setBusy(true)
    setError(false)
    try {
      await openProviderLogin(kind)
      setWaiting(true)
    } catch {
      setError(true)
    } finally {
      setBusy(false)
    }
  }

  useTabReturnRefresh(() => {
    void refreshProvider(kind).then((status) => {
      if (status.auth.state === 'loggedIn') {
        setWaiting(false)
        onSignedIn?.(status)
      }
    }).catch(() => setError(true))
  }, waiting)

  if (kind === 'geminiCli') {
    return <p>Sign in through Gemini CLI, then retry.</p>
  }

  return (
    <div className="flex flex-wrap items-center gap-2 text-[13px] text-muted-foreground">
      {label && <span>{label} · Not signed in</span>}
      <Button variant="secondary" disabled={busy} onClick={() => void login()} aria-label={label ? `Sign in to ${label}` : 'Sign in'}>
        <LogIn aria-hidden="true" className="size-4" /> Sign in
      </Button>
      {error ? <span role="alert">Could not check sign-in. Check Settings → Providers.</span>
        : waiting && <span role="status">Complete sign-in in the CLI window.</span>}
    </div>
  )
}
