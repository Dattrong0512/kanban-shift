import { PullRequestPage } from '../features/git/PullRequestPage'
import type { GitCheckout } from '../features/git/checkoutApi'

/** The pull request of the checkout that is open in the Git panel. */
export function PullRequestTab({ projectId, checkout, startCreating, onOpenFile }: {
  projectId: string
  checkout: GitCheckout | null
  startCreating: boolean
  onOpenFile: (path: string) => void
}) {
  if (!checkout?.ticketId || checkout.missing) {
    return <p className="p-4 text-ui text-muted-foreground">Choose the workspace of a ticket to see its pull request.</p>
  }

  return (
    <div className="min-h-0 flex-1 overflow-y-auto">
      <PullRequestPage
        key={`${checkout.id}-${startCreating ? 'create' : 'view'}`}
        projectId={projectId}
        ticketId={checkout.ticketId}
        checkout={checkout}
        startCreating={startCreating}
        onOpenFile={onOpenFile}
      />
    </div>
  )
}
