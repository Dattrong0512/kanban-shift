import { X } from 'lucide-react'
import { useId } from 'react'
import { Button } from '../../shared/ui/Button'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import type { WorkspaceChangesDto } from './gitApi'
import { MultiFileDiffFeed } from './MultiFileDiffFeed'

/** What changed between a checkpoint and the workspace now. */
export function CheckpointChangesDialog({ id, changes, onClose }: { id: string; changes: WorkspaceChangesDto; onClose: () => void }) {
  const titleId = useId()
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, onCancel: onClose })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-3 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        className="flex h-[90vh] w-full max-w-5xl flex-col overflow-hidden rounded-dialog border border-border bg-background shadow-card-drag focus:outline-none"
      >
        <header className="flex h-11 shrink-0 items-center justify-between gap-2 border-b border-border bg-surface px-4">
          <h2 id={titleId} className="text-title font-semibold text-foreground">
            Changes of this checkpoint
          </h2>
          <Button ref={initialFocusRef} variant="icon" aria-label="Close" onClick={onClose} className="size-8">
            <X aria-hidden="true" className="size-4" />
          </Button>
        </header>
        {/* A checkout key without a checkout: everything to show is already here. */}
        <MultiFileDiffFeed viewKey={`checkout:checkpoint:${id}`} changes={changes} emptyText="No changes" className="min-h-0 flex-1" />
      </section>
    </div>
  )
}
