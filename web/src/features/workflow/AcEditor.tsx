import { useState } from 'react'
import { CheckCircle2, Plus, Trash2 } from 'lucide-react'

interface Props {
  initial: string[]
  busy: boolean
  onConfirm: (items: string[]) => Promise<boolean>
}

/** D30: Jira had no AC; the agent proposed some. The user edits and confirms them ("KanbanShift-defined", never written to Jira). */
export function AcEditor({ initial, busy, onConfirm }: Props) {
  const [items, setItems] = useState<string[]>(initial.length > 0 ? initial : [''])
  const filled = items.map((i) => i.trim()).filter((i) => i.length > 0)

  return (
    <section aria-label="Confirm acceptance criteria" className="flex flex-col gap-2 border-b border-warning/60 bg-warning/5 p-3">
      <h3 className="text-[12px] font-semibold uppercase tracking-wide text-warning">Confirm acceptance criteria</h3>
      <p className="text-[12px] text-muted-foreground">Jira has none. These were proposed by the agent: edit them, then confirm. They stay in KanbanShift.</p>
      <ol className="flex flex-col gap-1.5">
        {items.map((text, i) => (
          <li key={i} className="flex items-start gap-1.5">
            <span className="mt-1.5 w-11 shrink-0 font-mono text-[12px] text-muted-foreground">AC-{i + 1}</span>
            <label htmlFor={`ac-${i}`} className="sr-only">
              Acceptance criterion {i + 1}
            </label>
            <textarea
              id={`ac-${i}`}
              value={text}
              rows={1}
              onChange={(e) => setItems((all) => all.map((x, j) => (j === i ? e.target.value : x)))}
              className="min-w-0 flex-1 resize-y rounded-card border border-border bg-background px-2 py-1 text-[13px]"
            />
            <button
              type="button"
              aria-label={`Remove AC-${i + 1}`}
              onClick={() => setItems((all) => all.filter((_, j) => j !== i))}
              className="inline-flex size-7 items-center justify-center rounded-card text-muted-foreground hover:bg-muted hover:text-danger"
            >
              <Trash2 aria-hidden="true" className="size-3.5" />
            </button>
          </li>
        ))}
      </ol>
      <div className="flex gap-2">
        <button
          type="button"
          onClick={() => setItems((all) => [...all, ''])}
          className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 text-[12px] font-semibold hover:bg-muted"
        >
          <Plus aria-hidden="true" className="size-3.5" /> Add criterion
        </button>
        <button
          type="button"
          disabled={busy || filled.length === 0}
          onClick={() => void onConfirm(filled)}
          className="ml-auto inline-flex h-7 items-center gap-1.5 rounded-card bg-primary px-2.5 text-[12px] font-semibold text-primary-foreground disabled:opacity-50"
        >
          <CheckCircle2 aria-hidden="true" className="size-3.5" /> Confirm {filled.length} AC
        </button>
      </div>
    </section>
  )
}
