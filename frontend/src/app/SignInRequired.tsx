import { KeyRound } from 'lucide-react'
import { isMac } from '../lib/platform'

export function SignInRequired() {
  return (
    <main className="flex h-full items-center justify-center p-6">
      <div className="max-w-md rounded-card border border-border bg-surface p-6">
        <div className="mb-3 flex items-center gap-2 text-body font-semibold">
          <KeyRound aria-hidden="true" className="size-4 text-link" />
          Sign-in required
        </div>
        <p className="text-muted-foreground">
          KanbanShift only accepts pages that it opened itself. Choose <strong className="font-medium text-foreground">Open KanbanShift</strong> or{' '}
          <strong className="font-medium text-foreground">Open in browser</strong> in the menu of its icon {isMac ? 'in the menu bar' : 'next to the clock'}.
        </p>
      </div>
    </main>
  )
}
