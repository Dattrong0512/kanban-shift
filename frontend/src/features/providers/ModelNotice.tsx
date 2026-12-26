import { CircleArrowUp } from 'lucide-react'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'

/** Says which CLI update brings the newest models. Renders nothing when the installed CLI has them. */
export function ModelNotice({ text }: { text?: string | null }) {
  if (!text) {
    return null
  }

  return (
    <p className="flex items-start gap-1.5 text-meta text-foreground">
      <CircleArrowUp aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
      <span className="min-w-0">
        <InlineCodeText text={text} />
      </span>
    </p>
  )
}
