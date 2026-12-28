import { useState } from 'react'
import { Download, PlayCircle, RotateCcw, X } from 'lucide-react'

const ACTION = 'inline-flex cursor-pointer items-center gap-1.5 rounded-pill px-2.5 py-1 font-medium text-link hover:bg-muted'

/** The only part that the real app does not have: what this page is and what to try. */
export function DemoBar() {
  const [open, setOpen] = useState(true)
  if (!open) {
    return null
  }

  return (
    <aside
      aria-label="About this demo"
      className="flex flex-wrap items-center justify-center gap-x-2 border-t border-border bg-card px-3.5 py-1 text-ui text-foreground"
    >
      <PlayCircle aria-hidden="true" className="size-4 shrink-0 text-primary" />
      <span>Demo with sample data. Go to <strong>Board</strong>, double-click <strong>SHOP-21</strong> in Backlog and press <strong>Start ticket</strong>.</span>
      <button type="button" className={ACTION} onClick={() => window.location.reload()}>
        <RotateCcw aria-hidden="true" className="size-3.5" />
        Restart
      </button>
      <a className={ACTION} href="https://github.com/Dattrong0512/kanban-shift#readme">
        <Download aria-hidden="true" className="size-3.5" />
        Install
      </a>
      <button type="button" aria-label="Hide" className={ACTION} onClick={() => setOpen(false)}>
        <X aria-hidden="true" className="size-3.5" />
      </button>
    </aside>
  )
}
