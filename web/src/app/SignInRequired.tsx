import { KeyRound } from 'lucide-react'

export function SignInRequired() {
  return (
    <main className="flex h-full items-center justify-center p-6">
      <div className="max-w-md rounded-card border border-border bg-surface p-6">
        <div className="mb-3 flex items-center gap-2 text-[16px] font-semibold">
          <KeyRound aria-hidden="true" className="size-4 text-primary" />
          Sign-in required
        </div>
        <p className="text-muted-foreground">
          KanbanShift only accepts browser tabs it opened itself. Run <code className="font-mono text-foreground">kanban-shift.exe</code>{' '}
          again — the running instance will open a new, signed-in tab.
        </p>
      </div>
    </main>
  )
}
