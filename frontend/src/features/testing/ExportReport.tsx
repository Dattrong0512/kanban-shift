import { useId, useState } from 'react'
import { ChevronDown, Download } from 'lucide-react'
import { Button } from '../../shared/ui'
import { reportUrl } from './testReportApi'

const LINK = 'inline-flex h-9 items-center gap-2 rounded-pill border border-border bg-card px-4 text-ui font-medium text-foreground hover:bg-muted/70'

/** Downloads the verification report. Pictures, videos and traces can show secrets, so the report never has them. */
export function ExportReport({ ticketId }: { ticketId: string }) {
  const [open, setOpen] = useState(false)
  const [withJiraText, setWithJiraText] = useState(true)
  const panelId = useId()

  return (
    <div className="flex min-w-0 flex-col gap-2">
      <Button aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(!open)}>
        <Download aria-hidden="true" className="size-4" />
        Export report
        <ChevronDown aria-hidden="true" className={`size-4 transition-transform duration-150 ${open ? 'rotate-180' : ''}`} />
      </Button>
      {open && (
        <div id={panelId} role="group" aria-label="Export report" className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
          <label className="flex items-center gap-2 text-ui text-foreground">
            <input type="checkbox" checked={withJiraText} onChange={(e) => setWithJiraText(e.target.checked)} />
            Include text from Jira
          </label>
          <div className="flex flex-wrap gap-2">
            <a className={LINK} href={reportUrl(ticketId, 'html', withJiraText)} download>
              HTML
            </a>
            <a className={LINK} href={reportUrl(ticketId, 'md', withJiraText)} download>
              Markdown
            </a>
          </div>
          <p className="text-meta text-muted-foreground">Screenshots, videos and traces stay on this computer.</p>
        </div>
      )}
    </div>
  )
}
