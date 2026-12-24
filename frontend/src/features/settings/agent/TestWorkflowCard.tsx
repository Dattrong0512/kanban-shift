import { Card, CardTitle, FIELD_INPUT_CLASS, Field } from '../../../shared/ui'
import type { ProjectWorkflowSettings } from '../../workflow/workflowApi'
import { useWorkflowSettings } from './useWorkflowSettings'

const SWITCHES: { key: 'protectTests' | 'autoFix'; label: string; hint: string }[] = [
  {
    key: 'protectTests',
    label: 'Protect existing tests',
    hint: 'Ask you before the tests run when the AI changed, renamed or deleted a test that was there before the ticket.',
  },
  {
    key: 'autoFix',
    label: 'Fix failed tests automatically',
    hint: 'The AI fixes code bugs and regressions by itself, up to 3 times. When off, the ticket waits for you.',
  },
]

/** D35: how a project handles failed and changed tests, and how much evidence it keeps. */
export function TestWorkflowCard({ projectId }: { projectId: string }) {
  const { settings, saving, error, save } = useWorkflowSettings(projectId)
  const disabled = settings === null || saving

  return (
    <Card as="section" aria-label="Tests" padding="md">
      <div className="flex flex-col gap-3">
        <CardTitle>Tests</CardTitle>
        {SWITCHES.map(({ key, label, hint }) => (
          <label key={key} className="flex cursor-pointer items-start gap-2.5">
            <input
              type="checkbox"
              checked={settings?.[key] ?? true}
              disabled={disabled}
              onChange={(e) => void save({ [key]: e.target.checked })}
              className="mt-1 size-4 accent-primary"
            />
            <span className="flex flex-col">
              <span className="text-foreground">{label}</span>
              <span className="text-muted-foreground">{hint}</span>
            </span>
          </label>
        ))}
        <Field id="settings-evidence-mode" label="Browser evidence" hint="Screenshots, videos and traces that a test run keeps." className="max-w-xs">
          <select
            value={settings?.evidenceMode ?? 'all'}
            disabled={disabled}
            onChange={(e) => void save({ evidenceMode: e.target.value as ProjectWorkflowSettings['evidenceMode'] })}
            className={FIELD_INPUT_CLASS}
          >
            <option value="all">For every test</option>
            <option value="failures">Only for failed tests</option>
          </select>
        </Field>
        {error && (
          <p role="alert" className="text-danger">
            {error}
          </p>
        )}
      </div>
    </Card>
  )
}
