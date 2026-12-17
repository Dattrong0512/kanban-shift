import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { RefreshCw, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS, Field } from '../../../components'
import { apiErrorMessage } from '../../../lib/api'
import { ProjectJsonEditor, ProjectSettingsSplit } from '../ProjectJsonEditor'
import { AgentItemRow } from './AgentItemRow'
import { RepositorySuggestionsSection } from './RepositorySuggestionsSection'
import {
  DEFAULT_HOOK_EVENTS,
  WORKFLOW_STEPS,
  actAutomationRule,
  applyScopedAutomationRules,
  createInitialRule,
  fetchAutomation,
  findGlobalOverrideName,
  hookFromJson,
  saveAutomationRule,
  serializeHook,
  validateHooksJson,
  type AutomationEntry,
  type AutomationOverview,
  type AutomationRule,
  type HooksJson,
} from './automationApi'
import { validateHooksEditorWithSchema } from './manifestSchema'

const HOOK_SUGGESTION_CATEGORIES = ['hooks'] as const

/** Settings -> AI agent -> Hooks: provider-agnostic lifecycle hooks, repository suggestions, and recent runs. */
export function HooksTab({ projectId, externalRefreshKey = 0 }: { projectId: string; externalRefreshKey?: number }) {
  const [data, setData] = useState<AutomationOverview | null>(null)
  const [draft, setDraft] = useState<AutomationRule>(() => createInitialRule('hook'))
  const [editing, setEditing] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [suggestionsRefreshKey, setSuggestionsRefreshKey] = useState(0)

  const load = useCallback(
    () =>
      fetchAutomation(projectId)
        .then((next) => {
          setData(next)
          setError(null)
        })
        .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load hooks.'))),
    [projectId],
  )

  useEffect(() => {
    void load()
  }, [load])

  const hooks = useMemo(() => (data?.rules ?? []).filter((entry) => entry.rule.kind === 'hook'), [data])
  const eventOptions = useMemo(() => {
    const base = data?.events.length ? data.events : [...DEFAULT_HOOK_EVENTS]

    if (!base.includes(draft.event)) {
      return [draft.event, ...base]
    }

    return base
  }, [data, draft.event])

  const canBlock = draft.event.startsWith('Before')

  const updateDraft = (change: Partial<AutomationRule>) => setDraft((prev) => ({ ...prev, ...change }))

  const resetDraft = () => {
    setDraft(createInitialRule('hook'))
    setEditing(false)
  }

  const submit = async (event: FormEvent) => {
    event.preventDefault()

    if (!draft.name.trim() || !draft.body.trim()) {
      return
    }

    setBusy(true)
    setError(null)

    try {
      await saveAutomationRule(projectId, {
        ...draft,
        kind: 'hook',
        name: draft.name.trim(),
        blocking: draft.event.startsWith('Before') ? draft.blocking : false,
      })
      resetDraft()
      setData(await fetchAutomation(projectId))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save the hook.'))
    } finally {
      setBusy(false)
    }
  }

  const runAction = async (entry: AutomationEntry, action: 'trust' | 'disable' | 'delete') => {
    if (action === 'delete' && !window.confirm(`Delete ${entry.rule.name}?`)) {
      return
    }

    setBusy(true)
    setError(null)

    try {
      await actAutomationRule(projectId, entry, action)
      setData(await fetchAutomation(projectId))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not update the hook.'))
    } finally {
      setBusy(false)
    }
  }

  const jsonValue = useMemo<HooksJson>(
    () => ({
      hooks: hooks.map((entry) => serializeHook(entry.rule)),
    }),
    [hooks],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as HooksJson
    const desired = payload.hooks.map(hookFromJson)

    setBusy(true)
    setError(null)

    try {
      await applyScopedAutomationRules(projectId, 'hook', data?.rules ?? [], desired)
      setData(await fetchAutomation(projectId))
    } catch (e) {
      await fetchAutomation(projectId)
        .then(setData)
        .catch(() => undefined)
      throw e
    } finally {
      setBusy(false)
    }
  }

  const handleRefresh = () => {
    void load()
    setSuggestionsRefreshKey((value) => value + 1)
  }

  return (
    <ProjectSettingsSplit
      editor={
        <ProjectJsonEditor
          title="Hooks JSON"
          description="Edit hook definitions directly and apply to update this project."
          hint="New or updated hooks stay disabled until you review and trust them. Skills and MCP tools are preserved."
          value={jsonValue}
          busy={busy}
          schemaDef="hooksManifest"
          validateWithSchema={validateHooksEditorWithSchema}
          validate={validateHooksJson}
          onApply={applyJson}
        />
      }
    >
      <Card as="section" aria-label="Hooks" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Hooks</CardTitle>
            <p className="text-[13px] text-muted-foreground">
              Run provider-agnostic lifecycle commands across workflow events. Every hook requires review and trust before running.
            </p>
          </div>
          <Button variant="secondary" disabled={busy} onClick={handleRefresh}>
            <RefreshCw aria-hidden="true" className="size-4" />
            Refresh
          </Button>
        </CardHeader>

        <div className="@container flex flex-col gap-4 p-4 text-[13px]">
          <RepositorySuggestionsSection
            projectId={projectId}
            categories={HOOK_SUGGESTION_CATEGORIES}
            refreshKey={suggestionsRefreshKey + externalRefreshKey}
            onTrusted={load}
          />

          <form onSubmit={(e) => void submit(e)} aria-label="Hook form" className="flex flex-col gap-3 rounded-card border border-border bg-surface p-3.5">
            <fieldset disabled={busy} className="flex min-w-0 flex-col gap-3">
              <div className="grid gap-3 @[480px]:grid-cols-3">
                <Field id="settings-hook-name" label="Name" className="min-w-0">
                  <input
                    value={draft.name}
                    placeholder="check-status"
                    onChange={(e) => updateDraft({ name: e.target.value })}
                    className={FIELD_INPUT_CLASS}
                  />
                </Field>
                <Field id="settings-hook-event" label="Event" className="min-w-0">
                  <select
                    value={draft.event}
                    onChange={(e) => {
                      const nextEvent = e.target.value
                      updateDraft({
                        event: nextEvent,
                        blocking: nextEvent.startsWith('Before') ? draft.blocking : false,
                      })
                    }}
                    className={FIELD_INPUT_CLASS}
                  >
                    {eventOptions.map((eventName) => (
                      <option key={eventName} value={eventName}>
                        {eventName}
                      </option>
                    ))}
                  </select>
                </Field>
                <Field id="settings-hook-step" label="Step" className="min-w-0">
                  <select value={draft.step} onChange={(e) => updateDraft({ step: e.target.value })} className={FIELD_INPUT_CLASS}>
                    <option value="*">All steps</option>
                    {WORKFLOW_STEPS.map((step) => (
                      <option key={step} value={step}>
                        {step}
                      </option>
                    ))}
                  </select>
                </Field>
              </div>

              <div className="grid gap-3 @[480px]:grid-cols-2">
                <Field id="settings-hook-order" label="Order" className="min-w-0">
                  <input
                    type="number"
                    min={0}
                    max={999}
                    value={draft.order}
                    onChange={(e) => updateDraft({ order: Number(e.target.value) })}
                    className={FIELD_INPUT_CLASS}
                  />
                </Field>
                <Field id="settings-hook-timeout" label="Timeout (s)" className="min-w-0">
                  <input
                    type="number"
                    min={1}
                    max={300}
                    value={draft.timeout}
                    onChange={(e) => updateDraft({ timeout: Number(e.target.value) })}
                    className={FIELD_INPUT_CLASS}
                  />
                </Field>
              </div>

              <div className="flex flex-wrap items-center gap-4">
                <label className={`inline-flex items-center gap-2 text-[13px] ${canBlock ? 'text-foreground' : 'text-muted-foreground'}`}>
                  <input
                    type="checkbox"
                    checked={canBlock ? draft.blocking : false}
                    disabled={!canBlock}
                    onChange={(e) => updateDraft({ blocking: e.target.checked })}
                  />
                  <span>Blocking</span>
                </label>

                <label className="inline-flex items-center gap-2 text-[13px] text-foreground">
                  <input type="checkbox" checked={draft.repoRoot} onChange={(e) => updateDraft({ repoRoot: e.target.checked })} />
                  <span>Run from repository root</span>
                </label>

                <label className="inline-flex items-center gap-2 text-[13px] text-foreground">
                  <input type="checkbox" checked={draft.global} onChange={(e) => updateDraft({ global: e.target.checked })} />
                  <span>All projects</span>
                </label>
              </div>

              <Field
                id="settings-hook-body"
                label="Command / script"
                hint="Single command only: echo, dir, ver, Git status/diff/log/rev-parse, and dotnet build/test/format."
              >
                <textarea
                  rows={2}
                  placeholder="git status --short"
                  value={draft.body}
                  onChange={(e) => updateDraft({ body: e.target.value })}
                  className="w-full rounded-input border border-input bg-card p-3 font-mono text-[12.5px] text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50"
                />
              </Field>
            </fieldset>

            <div className="flex flex-wrap items-center gap-2">
              <Button type="submit" variant="primary" disabled={busy || !draft.name.trim() || !draft.body.trim()}>
                Save for review
              </Button>
              {editing && (
                <Button variant="secondary" disabled={busy} onClick={resetDraft}>
                  Cancel
                </Button>
              )}
            </div>
          </form>

          {error && (
            <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
              <XCircle aria-hidden="true" className="size-4 shrink-0" />
              <span>{error}</span>
            </p>
          )}

          {data && hooks.length === 0 && <p className="text-[14px] text-muted-foreground">No hooks configured yet.</p>}

          {hooks.length > 0 && (
            <div aria-label="Configured hooks" className="flex flex-col gap-2.5">
              {hooks.map((entry) => (
                <AgentItemRow
                  key={`${entry.id}-${entry.version}`}
                  entry={entry}
                  overridesGlobalName={findGlobalOverrideName(entry, hooks)}
                  busy={busy}
                  onTrust={() => void runAction(entry, 'trust')}
                  onDisable={() => void runAction(entry, 'disable')}
                  onEdit={() => {
                    setDraft({ ...entry.rule })
                    setEditing(true)
                  }}
                  onDelete={() => void runAction(entry, 'delete')}
                />
              ))}
            </div>
          )}

          <section aria-label="Hook runs" className="flex flex-col gap-2 border-t border-border pt-4">
            <h3 className="text-[13px] font-semibold text-muted-foreground">Recent hook runs</h3>
            {(!data || data.runs.length === 0) && <p className="text-[13px] text-muted-foreground">No hook runs recorded yet.</p>}
            {data?.runs.map((run, index) => (
              <details key={`${run.name}-${run.at}-${index}`} className="rounded-card border border-border bg-surface p-3">
                <summary className="cursor-pointer text-[13px]">
                  {run.name} · {run.event} · {run.status} · {new Date(run.at).toLocaleString()}
                </summary>
                <pre className="mt-2 whitespace-pre-wrap rounded-input bg-muted p-2 font-mono text-[12.5px]">{run.output}</pre>
              </details>
            ))}
          </section>
        </div>
      </Card>
    </ProjectSettingsSplit>
  )
}
