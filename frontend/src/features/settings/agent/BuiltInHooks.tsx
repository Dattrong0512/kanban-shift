import { ShieldCheck } from 'lucide-react'
import type { BuiltInHookEntry } from './automationApi'
import { useWorkflowSettings } from './useWorkflowSettings'

/** Checks that come with KanbanShift. They run after the project's own hooks and have no command to edit or trust. */
export function BuiltInHooks({ projectId, hooks }: { projectId: string; hooks: BuiltInHookEntry[] }) {
  const { settings, saving, error, save } = useWorkflowSettings(projectId)

  if (hooks.length === 0) {
    return null
  }

  return (
    <section aria-label="Built-in hooks" className="flex flex-col gap-2.5">
      <h3 className="text-ui font-semibold text-foreground">Built-in</h3>
      {hooks.map((hook) => (
        <label key={hook.name} className="flex cursor-pointer items-start gap-2.5 rounded-card border border-border bg-surface p-3.5">
          <ShieldCheck aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-muted-foreground" />
          <span className="flex min-w-0 flex-1 flex-col gap-0.5">
            <span className="text-foreground">
              {hook.name} <span className="text-meta text-muted-foreground">{hook.event}</span>
            </span>
            <span className="text-muted-foreground">{hook.description}</span>
          </span>
          <input
            type="checkbox"
            aria-label={`Run ${hook.name}`}
            checked={settings?.protectTests ?? true}
            disabled={settings === null || saving}
            onChange={(e) => void save({ protectTests: e.target.checked })}
            className="mt-1 size-4 accent-primary"
          />
        </label>
      ))}
      {error && (
        <p role="alert" className="text-danger">
          {error}
        </p>
      )}
    </section>
  )
}
