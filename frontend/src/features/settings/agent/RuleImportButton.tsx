import { useRef } from 'react'
import { Upload } from 'lucide-react'
import { Button } from '../../../shared/ui'
import { apiErrorMessage } from '../../../lib/api'

export function RuleImportButton({ label, accept, disabled, onRead, onError }: {
  label: string
  accept: string
  disabled: boolean
  onRead: (name: string, contents: string) => void | Promise<void>
  onError: (error: string) => void
}) {
  const input = useRef<HTMLInputElement>(null)

  return (
    <>
      <Button variant="secondary" disabled={disabled} onClick={() => input.current?.click()}>
        <Upload aria-hidden="true" className="size-4" />
        {label}
      </Button>
      <input
        ref={input}
        type="file"
        accept={accept}
        aria-label={label}
        disabled={disabled}
        hidden
        onChange={async (event) => {
          const file = event.currentTarget.files?.[0]
          event.currentTarget.value = ''

          if (!file) return
          if (file.size > 65_536) {
            onError('Choose a file up to 64 KB.')
            return
          }

          try {
            const contents = new TextDecoder('utf-8', { fatal: true }).decode(await file.arrayBuffer())
            await onRead(file.name, contents)
          } catch (error) {
            onError(apiErrorMessage(error, 'Could not import this file.'))
          }
        }}
      />
    </>
  )
}
