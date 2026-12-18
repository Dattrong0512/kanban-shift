import type { Realtime } from '../../lib/realtime'

export interface UsageViewProps {
  realtime?: Realtime | null
  onOpenTicket?: (ticketId: string) => void
}

/**
 * Usage view slot mounted under the 64px left rail's `Usage` route.
 * Phase 4 (@usage-view) replaces this body with the live `/api/usage` dashboard using the same props contract.
 */
export function UsageView({ realtime: _realtime, onOpenTicket: _onOpenTicket }: UsageViewProps) {
  void _realtime
  void _onOpenTicket

  return (
    <div className="flex h-full min-h-0 flex-1 flex-col overflow-y-auto">
      <div className="mx-auto flex w-full max-w-[1180px] flex-col gap-4 p-6">
        <h1 className="font-serif text-[24px] font-medium leading-tight text-foreground">Usage</h1>
        <p className="text-[14px] text-muted-foreground">
          Token usage, daily breakdowns, and subscription quota meters appear here once usage reporting is available.
        </p>
      </div>
    </div>
  )
}
