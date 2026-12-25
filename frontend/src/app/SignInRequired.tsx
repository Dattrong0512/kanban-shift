import { CheckCircle2, KeyRound } from 'lucide-react'
import { formatVersion } from '../features/system/useAppUpdate'
import { programName } from '../lib/platform'

export interface SignInRequiredProps {
  updatedToVersion?: string | null
}

export function SignInRequired({ updatedToVersion = null }: SignInRequiredProps = {}) {
  const versionLabel = formatVersion(updatedToVersion)

  if (versionLabel) {
    return (
      <main className="flex h-full items-center justify-center p-6">
        <div className="max-w-md rounded-card border border-border bg-surface p-6">
          <div className="mb-3 flex items-center gap-2 text-body font-semibold text-foreground">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
            <span>Updated to {versionLabel}</span>
          </div>
          <p className="text-muted-foreground">
            Updated to {versionLabel} — KanbanShift restarted and opened a fresh signed-in tab. You can close this tab.
          </p>
        </div>
      </main>
    )
  }

  return (
    <main className="flex h-full items-center justify-center p-6">
      <div className="max-w-md rounded-card border border-border bg-surface p-6">
        <div className="mb-3 flex items-center gap-2 text-body font-semibold">
          <KeyRound aria-hidden="true" className="size-4 text-link" />
          Sign-in required
        </div>
        <p className="text-muted-foreground">
          KanbanShift only accepts browser tabs it opened itself. Run <code className="font-mono text-foreground">{programName}</code>{' '}
          again — the running instance will open a new, signed-in tab.
        </p>
      </div>
    </main>
  )
}
