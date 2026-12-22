import { useState, type ReactNode } from 'react'
import { CheckCircle2, FileDown, Pencil, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Markdown } from '../../shared/ui/Markdown'
import { apiErrorMessage } from '../../lib/api'
import { exportPlan, planStatusLabel, type Plan } from './workflowApi'

interface Props {
  ticketId: string
  plan: Plan
  canEdit: boolean
  busy: boolean
  /** Optional controlled export confirmation, so the header "Export plan" menu item can open it. */
  confirmExport?: boolean
  onConfirmExportChange?: (open: boolean) => void
  /** Shown next to the actions instead of the version and status line. */
  title?: ReactNode
  onSave: (markdown: string) => Promise<boolean>
}

/** D16: the plan (sanitized Markdown), editing it as a new version that is reviewed again, and manual export to the repo. */
export function PlanSection({ ticketId, plan, canEdit, busy, confirmExport: controlledConfirm, onConfirmExportChange, title, onSave }: Props) {
  const [draft, setDraft] = useState<string | null>(null)
  const [localConfirm, setLocalConfirm] = useState(false)
  const [exported, setExported] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const confirmExport = controlledConfirm ?? localConfirm

  const setConfirmExport = (open: boolean) => {
    if (controlledConfirm === undefined) {
      setLocalConfirm(open)
    }

    onConfirmExportChange?.(open)
  }

  const save = async () => {
    if (draft !== null && (await onSave(draft))) {
      setDraft(null)
    }
  }

  const doExport = async () => {
    setError(null)

    try {
      const r = await exportPlan(ticketId)
      setExported(r.path)
      setConfirmExport(false)
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not export the plan.'))
    }
  }

  return (
    <section aria-label="Plan" className="flex flex-col gap-2.5">
      <div className="flex flex-wrap items-start gap-2">
        {title ?? (
          <span className="text-[13px] text-muted-foreground">
            v{plan.version} · {planStatusLabel(plan)}
            {plan.createdBy === 'user' ? ' · edited by you' : ''}
          </span>
        )}
        {draft === null && (
          <div className="ml-auto flex flex-wrap gap-2">
            <Button
              variant="secondary"
              disabled={!canEdit || busy}
              onClick={() => setDraft(plan.markdown)}
              title={canEdit ? 'Edit the plan; it is reviewed again' : 'Stop the running step to edit the plan'}
              className="h-8 px-3 text-[13px]"
            >
              <Pencil aria-hidden="true" className="size-3.5" /> Edit
            </Button>
            <Button variant="ghost" disabled={busy} onClick={() => setConfirmExport(true)} className="h-8 px-3 text-[13px]">
              <FileDown aria-hidden="true" className="size-3.5" /> Export
            </Button>
          </div>
        )}
      </div>

      {confirmExport && (
        <div
          role="group"
          aria-label="Confirm export"
          className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-surface p-2.5 text-[12px]"
        >
          <span className="text-muted-foreground">Writes the plan to docs/plans in this workspace and counts as a file change.</span>
          <div className="ml-auto flex gap-2">
            <Button variant="secondary" onClick={() => void doExport()} className="h-8 px-3 text-[12px]">
              Export
            </Button>
            <Button variant="ghost" onClick={() => setConfirmExport(false)} className="h-8 px-3 text-[12px]">
              Cancel
            </Button>
          </div>
        </div>
      )}
      {exported && (
        <p role="status" className="flex items-center gap-1.5 text-[12px] text-success">
          <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Exported to {exported}</span>
        </p>
      )}
      {error && (
        <p role="alert" className="flex items-center gap-1.5 text-[12px] text-danger">
          <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{error}</span>
        </p>
      )}

      {draft === null ? (
        <>
          <Markdown text={plan.markdown} className="text-[13px]" />
          {plan.acMapping.length > 0 && (
            <ul className="flex flex-col gap-1.5 border-t border-border pt-2 text-[12px]">
              {plan.acMapping.map((m) => (
                <li key={m.criterionId} className="flex gap-2">
                  <span className="w-12 shrink-0 font-mono text-[12.5px] text-muted-foreground">{m.criterionId}</span>
                  <span>{m.approach}</span>
                </li>
              ))}
            </ul>
          )}
        </>
      ) : (
        <div className="flex flex-col gap-2">
          <label htmlFor="plan-editor" className="sr-only">
            Plan text
          </label>
          <textarea
            id="plan-editor"
            value={draft}
            onChange={(e) => setDraft(e.target.value)}
            rows={10}
            className="w-full resize-y rounded-input border border-input bg-card px-2.5 py-2 font-mono text-[12.5px] text-foreground"
          />
          <p className="text-[12px] text-muted-foreground">Saving creates plan v{plan.version + 1} and runs Plan Review.</p>
          <div className="flex gap-2">
            <Button
              variant="primary"
              disabled={busy || !draft.trim() || draft.trim() === plan.markdown.trim()}
              onClick={() => void save()}
              className="h-8 px-3 text-[13px]"
            >
              Save
            </Button>
            <Button variant="ghost" onClick={() => setDraft(null)} className="h-8 px-3 text-[13px]">
              Cancel
            </Button>
          </div>
        </div>
      )}
    </section>
  )
}
