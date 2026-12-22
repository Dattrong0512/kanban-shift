import { useState } from 'react'
import { ArrowRightLeft } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { terminalProviderLabel } from '../agents/terminalApi'
import type { ProviderKind } from '../providers/providerApi'

/** A provider change the user still has to confirm. */
export interface PendingAgentSwitch {
  from: ProviderKind
  provider: ProviderKind
  model: string | null
  effort: string | null
  /** The target already has an earlier conversation on this ticket that can be reopened. */
  returning: boolean
  /** The current agent is in the middle of an answer. */
  running: boolean
  /** Message to send again after the switch (its first agent failed). */
  resendText: string | null
}

interface Props {
  pending: PendingAgentSwitch
  workflowProvider: ProviderKind | null
  busy: boolean
  onCancel: () => void
  onConfirm: (includeSummary: boolean) => void
}

/** D8: switching agents ends the current session, so it always asks first and says what the next agent will know. */
export function SwitchAgentDialog({ pending, workflowProvider, busy, onCancel, onConfirm }: Props) {
  const [includeSummary, setIncludeSummary] = useState(true)
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, busy, onCancel })
  const from = terminalProviderLabel(pending.from)
  const to = terminalProviderLabel(pending.provider)

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="switch-agent-title"
        aria-describedby="switch-agent-body"
        className="flex w-full max-w-md flex-col gap-4 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <div className="flex items-start gap-3">
          <ArrowRightLeft aria-hidden="true" className="mt-1 size-5 shrink-0 text-primary" />
          <div className="flex min-w-0 flex-col gap-2">
            <h2 id="switch-agent-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              {pending.returning ? `Return to your ${to} conversation?` : `Switch to ${to}?`}
            </h2>
            <div id="switch-agent-body" className="flex flex-col gap-1.5 text-[14px] leading-relaxed text-muted-foreground">
              <p>
                {pending.running ? `${from} is still working and will be stopped.` : `The ${from} session will end.`}{' '}
                {pending.returning ? `${to} continues its earlier conversation.` : `${to} starts a new conversation.`} You can switch back later.
              </p>
              {pending.resendText && <p>Your last message is sent again.</p>}
              {workflowProvider && workflowProvider !== pending.provider && (
                <p>Only the chat changes. Workflow steps keep using {terminalProviderLabel(workflowProvider)}.</p>
              )}
            </div>
          </div>
        </div>
        <label className="flex cursor-pointer items-start gap-2.5 rounded-lg border border-border bg-surface p-3 text-[14px]">
          <input
            type="checkbox"
            checked={includeSummary}
            disabled={busy}
            onChange={(e) => setIncludeSummary(e.target.checked)}
            className="mt-1 size-4 accent-primary"
          />
          <span className="flex flex-col">
            <span className="text-foreground">Include a summary</span>
            <span className="text-muted-foreground">
              {pending.returning ? `Sends ${to} what it missed in this chat.` : `Sends recent messages from this chat to ${to}.`}
            </span>
          </span>
        </label>
        <div className="flex justify-end gap-2">
          <Button ref={initialFocusRef} variant="secondary" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={() => onConfirm(includeSummary)}>
            {pending.returning ? `Return to ${to}` : `Switch to ${to}`}
          </Button>
        </div>
      </section>
    </div>
  )
}
