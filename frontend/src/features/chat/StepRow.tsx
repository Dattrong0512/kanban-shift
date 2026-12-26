import { useState } from 'react'
import { AlertTriangle, CheckCircle2, MinusCircle, XCircle } from 'lucide-react'
import { Markdown } from '../../shared/ui/Markdown'
import type { ChatStepEntry } from './chatStreamModel'

const STEP_ICON = {
  success: { icon: CheckCircle2, tone: 'text-success' },
  danger: { icon: XCircle, tone: 'text-danger' },
  warning: { icon: AlertTriangle, tone: 'text-warning' },
  neutral: { icon: MinusCircle, tone: 'text-muted-foreground' },
} as const

const LONG_SUMMARY = 280

const TAB_LABEL = { plan: 'Open Plan', changes: 'Open Changes', test: 'Open Verification' } as const

interface Props {
  entry: ChatStepEntry
  onOpenTab?: (tab: 'plan' | 'changes' | 'test') => void
  onToggleAccordion?: () => void
}

/** One finished workflow step between the chat messages. */
export function StepRow({ entry, onOpenTab, onToggleAccordion }: Props) {
  const [expanded, setExpanded] = useState(false)
  const { icon: Icon, tone } = STEP_ICON[entry.outcome]
  const { tab } = entry
  const summary = entry.summary?.trim() ?? ''
  const long = summary.length > LONG_SUMMARY

  return (
    <section aria-label={`${entry.title}: ${entry.label}`} className="flex flex-col gap-1.5 border-l-2 border-border pl-3.5">
      <div className="flex flex-wrap items-center gap-2 text-ui">
        <Icon aria-hidden="true" className={`size-4 shrink-0 ${tone}`} />
        <span className="font-medium text-foreground">{entry.title}</span>
        <span className="text-muted-foreground">{entry.label}</span>
        {tab && onOpenTab && (
          <button
            type="button"
            onClick={() => onOpenTab(tab)}
            className="ml-auto cursor-pointer rounded-md px-1.5 font-medium text-link hover:underline"
          >
            {TAB_LABEL[tab]}
          </button>
        )}
      </div>
      {summary && (
        <div className={long && !expanded ? 'line-clamp-3' : undefined}>
          <Markdown text={summary} className="text-ui" />
        </div>
      )}
      {long && (
        <button
          type="button"
          aria-expanded={expanded}
          onClick={() => {
            onToggleAccordion?.()
            setExpanded((prev) => !prev)
          }}
          className="cursor-pointer self-start text-ui text-muted-foreground hover:text-foreground"
        >
          {expanded ? 'Show less' : 'Show more'}
        </button>
      )}
    </section>
  )
}
