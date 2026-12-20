import { useLayoutEffect, useRef } from 'react'
import { CheckCircle2, XCircle } from 'lucide-react'
import { InlineCodeText } from '../../../components/InlineCodeText'

export interface FormFeedbackProps {
  error?: string | null
  status?: string | null
  focusOnError?: boolean
}

/**
 * Inline Warm Paper feedback (`role="alert"` / `role="status"`) placed directly adjacent to a form's submit action.
 * Scrolls into view and moves focus to the alert whenever an error message appears.
 */
export function FormFeedback({ error = null, status = null, focusOnError = true }: FormFeedbackProps) {
  const alertRef = useRef<HTMLParagraphElement>(null)

  useLayoutEffect(() => {
    if (!error || !focusOnError) {
      return
    }

    const el = alertRef.current

    if (!el) {
      return
    }

    if (typeof el.scrollIntoView === 'function') {
      el.scrollIntoView({ block: 'nearest' })
    }

    el.focus({ preventScroll: true })
  }, [error, focusOnError])

  if (!error && !status) {
    return null
  }

  return (
    <div className="flex flex-col gap-1.5">
      {status && (
        <p role="status" className="flex flex-wrap items-center gap-1.5 text-[13px] text-foreground">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
          <span>
            <InlineCodeText text={status} />
          </span>
        </p>
      )}
      {error && (
        <p
          ref={alertRef}
          tabIndex={-1}
          role="alert"
          className="flex flex-wrap items-center gap-1.5 rounded-input text-[13px] text-danger"
        >
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>
            <InlineCodeText text={error} />
          </span>
        </p>
      )}
    </div>
  )
}
