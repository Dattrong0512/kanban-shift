import { useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { Button, Card, CardHeader, CardTitle, Field, FIELD_INPUT_CLASS } from '../../shared/ui'
import { DeleteEvidenceDialog } from './DeleteEvidenceDialog'
import { GIGABYTE, previewRetention, saveEvidenceSettings, type EvidenceSettingsValues, type RetentionPreview } from './evidenceApi'

const MAX_RUNS = 1000

interface Props {
  settings: EvidenceSettingsValues
  onSaved: () => void
}

/** The size warning and the optional rule that keeps only the latest runs of each ticket. */
export function EvidenceRules({ settings, onSaved }: Props) {
  const [limit, setLimit] = useState(String(Number((settings.warnBytes / GIGABYTE).toFixed(2))))
  const [keep, setKeep] = useState(settings.keepRuns != null)
  const [runs, setRuns] = useState(String(settings.keepRuns ?? 5))
  const [preview, setPreview] = useState<RetentionPreview | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const gigabytes = Number(limit)
  const keepRuns = Number(runs)
  const limitError = limit.trim() === '' || !(gigabytes >= 0.01 && gigabytes <= 1024) ? 'Enter a size between 0.01 and 1024 GB.' : null
  const runsError = keep && !(Number.isInteger(keepRuns) && keepRuns >= 1 && keepRuns <= MAX_RUNS) ? `Enter a number from 1 to ${MAX_RUNS}.` : null

  const save = async (confirmed: RetentionPreview | null) => {
    setBusy(true)
    setError(null)

    try {
      if (keep && !confirmed) {
        const next = await previewRetention(keepRuns)

        if (next.files > 0) {
          setPreview(next)
          return
        }
      }

      await saveEvidenceSettings({
        warnBytes: Math.round(gigabytes * GIGABYTE),
        keepRuns: keep ? keepRuns : null,
        files: confirmed?.files ?? 0,
        sizeBytes: confirmed?.sizeBytes ?? 0,
      })
      setPreview(null)
      onSaved()
    } catch (e) {
      setPreview(null)
      setError(apiErrorMessage(e, 'Could not save the storage rules.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <Card as="section" aria-label="Storage rules" padding="none">
      <CardHeader>
        <CardTitle serif>Storage rules</CardTitle>
      </CardHeader>
      <form
        className="flex flex-col gap-4 p-4"
        onSubmit={(e) => {
          e.preventDefault()

          if (!limitError && !runsError) {
            void save(null)
          }
        }}
      >
        <Field label="Warn when evidence uses more than (GB)" error={limitError}>
          <input type="number" min="0.01" max="1024" step="any" value={limit} onChange={(e) => setLimit(e.target.value)} className={`${FIELD_INPUT_CLASS} max-w-40`} />
        </Field>
        <div className="flex flex-col gap-2">
          <label className="inline-flex cursor-pointer items-center gap-2 text-ui text-foreground">
            <input type="checkbox" checked={keep} onChange={(e) => setKeep(e.target.checked)} className="size-4 accent-primary" />
            Keep only the latest runs of each ticket
          </label>
          {keep && (
            <Field label="Runs to keep" hint="Files of older runs are deleted after each new run. Results stay." error={runsError}>
              <input type="number" min="1" max={MAX_RUNS} value={runs} onChange={(e) => setRuns(e.target.value)} className={`${FIELD_INPUT_CLASS} max-w-40`} />
            </Field>
          )}
        </div>
        {error && (
          <p role="alert" className="text-ui text-danger">
            {error}
          </p>
        )}
        <Button type="submit" className="self-start" disabled={busy || limitError !== null || runsError !== null}>
          Save
        </Button>
      </form>
      {preview && (
        <DeleteEvidenceDialog
          runs={preview.runs}
          files={preview.files}
          sizeBytes={preview.sizeBytes}
          busy={busy}
          reason="With this rule, KanbanShift deletes older evidence now and after each new run, without asking again."
          onCancel={() => setPreview(null)}
          onConfirm={() => void save(preview)}
        />
      )}
    </Card>
  )
}
