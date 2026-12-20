import { useState, type FormEvent } from 'react'
import { CheckCircle2, Plus, Trash2 } from 'lucide-react'
import { Button } from '../../components/Button'

interface Props {
  initial: string[]
  busy: boolean
  formId?: string
  primarySubmit?: boolean
  onConfirm: (items: string[]) => Promise<boolean>
}

/** D30: Jira had no AC; the agent proposed some. The user edits and confirms them ("KanbanShift-defined", never written to Jira). */
export function AcEditor({ initial, busy, formId, primarySubmit = true, onConfirm }: Props) {
  const [items, setItems] = useState<string[]>(initial.length > 0 ? initial : [''])
  const filled = items.map((i) => i.trim()).filter((i) => i.length > 0)

  const submit = (e: FormEvent) => {
    e.preventDefault()

    if (busy || filled.length === 0) {
      return
    }

    void onConfirm(filled)
  }

  return (
    <form id={formId} onSubmit={submit} aria-label="Confirm acceptance criteria" className="flex flex-col gap-2.5">
      <p className="text-[13px] text-muted-foreground">Edit the proposed criteria below, then confirm to start planning.</p>
      <ol className="flex flex-col gap-2">
        {items.map((text, i) => (
          <li key={i} className="flex items-start gap-2">
            <span className="mt-2 w-12 shrink-0 font-mono text-[12.5px] text-muted-foreground">AC-{i + 1}</span>
            <label htmlFor={`ac-${i}`} className="sr-only">
              Acceptance criterion {i + 1}
            </label>
            <textarea
              id={`ac-${i}`}
              value={text}
              rows={1}
              onChange={(e) => setItems((all) => all.map((x, j) => (j === i ? e.target.value : x)))}
              className="min-w-0 flex-1 resize-y rounded-input border border-input bg-card px-2.5 py-1.5 text-[13px] text-foreground"
            />
            <Button
              variant="icon"
              aria-label={`Remove AC-${i + 1}`}
              onClick={() => setItems((all) => all.filter((_, j) => j !== i))}
              className="hover:text-danger"
            >
              <Trash2 aria-hidden="true" className="size-4" />
            </Button>
          </li>
        ))}
      </ol>
      <div className="flex flex-wrap items-center gap-2 pt-1">
        <Button variant="secondary" onClick={() => setItems((all) => [...all, ''])} className="px-3 text-[13px]">
          <Plus aria-hidden="true" className="size-3.5" /> Add criterion
        </Button>
        <Button variant={primarySubmit ? 'primary' : 'secondary'} type="submit" disabled={busy || filled.length === 0} className="ml-auto px-4 text-[13px]">
          <CheckCircle2 aria-hidden="true" className="size-4" /> Confirm {filled.length} AC
        </Button>
      </div>
    </form>
  )
}
