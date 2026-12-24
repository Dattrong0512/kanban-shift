import { useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { Button, Field, FIELD_INPUT_CLASS } from '../../shared/ui'
import { saveQaSettings, type QaSettings } from './browserQaApi'

interface Props {
  projectId: string
  settings: QaSettings | null
  onSaved: () => void
  onCancel?: () => void
}

/** How KanbanShift starts the project's app. The command runs on the user's computer, so saving needs an explicit approval. */
export function QaSettingsForm({ projectId, settings, onSaved, onCancel }: Props) {
  const [command, setCommand] = useState(settings?.startCommand ?? '')
  const [url, setUrl] = useState(settings?.url ?? '')
  const [minutes, setMinutes] = useState(String(settings?.timeLimitMinutes ?? 20))
  const [approved, setApproved] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const limit = Number(minutes)
  const minutesError = Number.isInteger(limit) && limit >= 2 && limit <= 60 ? null : 'Enter a number from 2 to 60.'

  const save = async () => {
    setBusy(true)
    setError(null)

    try {
      await saveQaSettings(projectId, { startCommand: command, url, timeLimitMinutes: limit, approved })
      onSaved()
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save the QA settings.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <form
      aria-label="QA settings"
      className="flex flex-col gap-3"
      onSubmit={(e) => {
        e.preventDefault()
        void save()
      }}
    >
      <Field label="Start command" hint="Runs in the ticket's workspace and must keep running, for example npm run dev.">
        <input
          value={command}
          onChange={(e) => {
            setCommand(e.target.value)
            setApproved(false)
          }}
          className={`${FIELD_INPUT_CLASS} font-mono`}
        />
      </Field>
      <Field label="Address of the app" hint="On this computer only. QA cannot open any other address.">
        <input value={url} onChange={(e) => setUrl(e.target.value)} placeholder="http://localhost:5173" className={FIELD_INPUT_CLASS} />
      </Field>
      <Field label="Time limit (minutes)" error={minutesError}>
        <input type="number" min="2" max="60" value={minutes} onChange={(e) => setMinutes(e.target.value)} className={`${FIELD_INPUT_CLASS} max-w-32`} />
      </Field>
      <label className="inline-flex cursor-pointer items-start gap-2 text-ui text-foreground">
        <input type="checkbox" checked={approved} onChange={(e) => setApproved(e.target.checked)} className="mt-0.5 size-4 shrink-0 accent-primary" />
        KanbanShift may run this command on my computer for every QA run of this project.
      </label>
      {error && (
        <p role="alert" className="text-ui text-danger">
          {error}
        </p>
      )}
      <div className="flex gap-2">
        <Button type="submit" disabled={busy || !approved || command.trim() === '' || url.trim() === '' || minutesError !== null}>
          Save
        </Button>
        {onCancel && (
          <Button variant="ghost" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
        )}
      </div>
    </form>
  )
}
