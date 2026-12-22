import { useEffect, useRef, useState } from 'react'
import { Button } from '../../shared/ui/Button'

interface Props {
  busy: boolean
  /** The plan has no code to change yet, so it only offers a new plan. */
  scopeOnly?: boolean
  autoFocus?: boolean
  onSend: (scope: boolean, text: string) => Promise<boolean>
  onCancel?: () => void
}

/** D8: ask for a change in the user's own words. Change code goes back to Implement, Change scope back to Plan. */
export function InlineRework({ busy, scopeOnly = false, autoFocus = false, onSend, onCancel }: Props) {
  const [text, setText] = useState('')
  const inputRef = useRef<HTMLTextAreaElement>(null)

  useEffect(() => {
    if (autoFocus) {
      inputRef.current?.focus()
    }
  }, [autoFocus])

  const send = async (scope: boolean) => {
    if (text.trim() && (await onSend(scope, text.trim()))) {
      setText('')
    }
  }

  return (
    <section aria-label="Request a change" className="flex flex-col gap-2">
      <label htmlFor="rework-text" className="text-[14px] font-medium text-foreground">
        What should change?
      </label>
      <textarea
        ref={inputRef}
        id="rework-text"
        value={text}
        onChange={(e) => setText(e.target.value)}
        rows={3}
        placeholder="Describe what should change…"
        className="w-full resize-y rounded-input border border-input bg-card px-3 py-2 text-[14px] text-foreground placeholder:text-muted-foreground"
      />
      <div className="flex flex-wrap justify-end gap-2">
        {onCancel && (
          <Button variant="ghost" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
        )}
        {!scopeOnly && (
          <Button variant="secondary" disabled={busy || !text.trim()} onClick={() => void send(false)} title="Back to Implement with this request">
            Change code
          </Button>
        )}
        <Button
          variant={scopeOnly ? 'primary' : 'secondary'}
          disabled={busy || !text.trim()}
          onClick={() => void send(true)}
          title="Back to Plan with this request"
        >
          {scopeOnly ? 'Send request' : 'Change scope'}
        </Button>
      </div>
    </section>
  )
}
