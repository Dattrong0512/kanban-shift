import { useState } from 'react'
import { CheckCircle2, Loader2, PlugZap, XCircle } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { testProvider, type ProviderKind, type ProviderTestResult } from './providerApi'

interface Props {
  kind: ProviderKind
  name: string
  disabled?: boolean
  onTested?: () => void
}

/** Checks a provider for real. A CLI can report "signed in" while the provider refuses that sign-in. */
export function ProviderTest({ kind, name, disabled = false, onTested }: Props) {
  const [busy, setBusy] = useState(false)
  const [result, setResult] = useState<ProviderTestResult | null>(null)
  const [error, setError] = useState<string | null>(null)

  const test = async () => {
    setBusy(true)
    setResult(null)
    setError(null)

    try {
      setResult(await testProvider(kind))
      onTested?.()
    } catch (e) {
      setError(apiErrorMessage(e, 'The test did not run.'))
    } finally {
      setBusy(false)
    }
  }

  const failed = error ?? (result && !result.ok ? result.detail : null)

  return (
    <div className="flex min-w-0 flex-wrap items-center gap-2">
      <Button
        variant="secondary"
        disabled={disabled || busy}
        aria-label={`Test ${name}`}
        title="Sends one short message with your plan"
        onClick={() => void test()}
      >
        {busy ? (
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
        ) : (
          <PlugZap aria-hidden="true" className="size-4" />
        )}
        {busy ? 'Testing…' : 'Test'}
      </Button>
      {result?.ok && (
        <p role="status" className="flex min-w-0 items-center gap-1 text-success">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
          Works · {result.model ?? 'default model'} · {(result.durationMs / 1000).toFixed(1)} s
        </p>
      )}
      {failed && (
        <p role="alert" className="flex min-w-0 items-start gap-1 text-danger">
          <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          <span className="min-w-0">
            <InlineCodeText text={failed} />
          </span>
        </p>
      )}
    </div>
  )
}
