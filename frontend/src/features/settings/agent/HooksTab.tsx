import { HookScope } from './HookScope'
import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { RefreshCw } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS, Field } from '../../../shared/ui'
import { apiErrorMessage } from '../../../lib/api'
import { ProjectJsonEditor, ProjectSettingsSplit } from '../ProjectJsonEditor'
import { RuleImportButton } from './RuleImportButton'
import { AgentItemRow } from './AgentItemRow'
import { BuiltInHooks } from './BuiltInHooks'
import { CopyRuleDialog } from './CopyRuleDialog'
import { FormFeedback } from '../../../shared/ui/FormFeedback'
import { RepositorySuggestionsSection } from './RepositorySuggestionsSection'
import {
  DEFAULT_HOOK_EVENTS,
  WORKFLOW_STEP_OPTIONS,
  actAutomationRule,
  applyScopedAutomationRules,
  createInitialRule,
  fetchAutomation,
  findGlobalOverrideName,
  formatStepScope,
  hookFromJson,
  isPlainObject,
  promoteAgentRule,
  saveAutomationRule,
  serializeHook,
  validateHooksJson,
  type AutomationEntry,
  type AutomationOverview,
  type AutomationRule,
  type CopyRuleResponse,
  type HooksJson,
  type HookJsonItem,
} from './automationApi'
import { validateHooksEditorWithSchema } from './manifestSchema'

const HOOK_SUGGESTION_CATEGORIES = ['hooks'] as const

function validateProjectHooksJson(parsed: unknown): string | null {
  const baseError = validateHooksJson(parsed)

  if (baseError) {
    return baseError
  }

  const payload = parsed as HooksJson

  for (let i = 0; i < payload.hooks.length; i += 1) {
    if (payload.hooks[i]?.global === true) {
      return `hooks[${i}].global cannot be true here. Manage global hooks in Settings -> Global defaults.`
    }
  }

  return null
}

/** Settings -> AI agent -> Hooks: project lifecycle hooks (plus read-only inherited global defaults), repository suggestions, and recent runs. */
export function HooksTab({ projectId, externalRefreshKey = 0 }: { projectId: string; externalRefreshKey?: number }) {
  const [data, setData] = useState<AutomationOverview | null>(null)
  const [draft, setDraft] = useState<AutomationRule>(() => createInitialRule('hook'))
  const [editing, setEditing] = useState(false)
  const [busy, setBusy] = useState(false)
  const [formError, setFormError] = useState<string | null>(null)
  const [formStatus, setFormStatus] = useState<string | null>(null)
  const [listError, setListError] = useState<string | null>(null)
  const [listStatus, setListStatus] = useState<string | null>(null)
  const [copyTarget, setCopyTarget] = useState<AutomationEntry | null>(null)
  const [suggestionsRefreshKey, setSuggestionsRefreshKey] = useState(0)
  const [syncToken, setSyncToken] = useState(0)

  const clearFeedback = () => {
    setFormError(null)
    setFormStatus(null)
    setListError(null)
    setListStatus(null)
  }

  const load = useCallback(
    () =>
      fetchAutomation(projectId)
        .then((next) => {
          setData(next)
          setListError(null)
        })
        .catch((e: unknown) => setListError(apiErrorMessage(e, 'Could not load hooks.'))),
    [projectId],
  )

  useEffect(() => {
    void load()
  }, [load, externalRefreshKey])

  const refreshAfterMutation = useCallback(async () => {
    const next = await fetchAutomation(projectId)
    setData(next)
    setSuggestionsRefreshKey((value) => value + 1)
    setSyncToken((value) => value + 1)
  }, [projectId])

  const hooks = useMemo(() => (data?.rules ?? []).filter((entry) => entry.rule.kind === 'hook'), [data])
  const projectHooks = useMemo(() => hooks.filter((entry) => !entry.rule.global), [hooks])
  const eventOptions = useMemo(() => {
    const base = data?.events.length ? data.events : [...DEFAULT_HOOK_EVENTS]

    if (!base.includes(draft.event)) {
      return [draft.event, ...base]
    }

    return base
  }, [data, draft.event])

  const canBlock = draft.event.startsWith('Before')
  const hasCustomStep =
    draft.step !== '*' && !WORKFLOW_STEP_OPTIONS.some((option) => option.value === draft.step)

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
    clearFeedback()

    try {
      await saveAutomationRule(projectId, {
        ...draft,
        kind: 'hook',
        name: draft.name.trim(),
        global: false,
        blocking: draft.event.startsWith('Before') ? draft.blocking : false,
      })
      resetDraft()
      await refreshAfterMutation()
      setFormStatus('Saved hook for review (disabled until trusted).')
    } catch (e) {
      setFormError(apiErrorMessage(e, 'Could not save the hook.'))
    } finally {
      setBusy(false)
    }
  }

  const runAction = async (entry: AutomationEntry, action: 'trust' | 'disable' | 'delete') => {
    if (action === 'delete' && !window.confirm(`Delete ${entry.rule.name}?`)) {
      return
    }

    setBusy(true)
    clearFeedback()

    try {
      await actAutomationRule(projectId, entry, action)
      await refreshAfterMutation()
    } catch (e) {
      setListError(apiErrorMessage(e, 'Could not update the hook.'))
    } finally {
      setBusy(false)
    }
  }

  const handlePromote = async (entry: AutomationEntry) => {
    setBusy(true)
    clearFeedback()

    try {
      await promoteAgentRule(entry.id)
      await refreshAfterMutation()
      setListStatus('Promoted to Global defaults (disabled until reviewed and trusted).')
    } catch (e) {
      setListError(apiErrorMessage(e, 'Could not promote the hook to Global defaults.'))
    } finally {
      setBusy(false)
    }
  }

  const handleCopied = (result: CopyRuleResponse, targetProjectNames: string[]) => {
    const count = result.copied.length > 0 ? result.copied.length : targetProjectNames.length
    clearFeedback()
    setListStatus(`Copied to ${count} ${count === 1 ? 'project' : 'projects'} as disabled and untrusted.`)
    void refreshAfterMutation().catch(() => undefined)
  }

  const handleSuggestionTrusted = useCallback(async () => {
    await refreshAfterMutation()
  }, [refreshAfterMutation])

  const jsonValue = useMemo<HooksJson>(
    () => ({
      hooks: projectHooks.map((entry) => serializeHook(entry.rule)),
    }),
    [projectHooks],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as HooksJson
    const desired = payload.hooks.map((item) => ({ ...hookFromJson(item), global: false }))

    setBusy(true)
    clearFeedback()

    try {
      await applyScopedAutomationRules(projectId, 'hook', projectHooks, desired)
      await refreshAfterMutation()
    } catch (e) {
      await fetchAutomation(projectId)
        .then((next) => {
          setData(next)
          setSuggestionsRefreshKey((value) => value + 1)
        })
        .catch(() => undefined)
      throw e
    } finally {
      setBusy(false)
    }
  }

  const importHooks = async (_fileName: string, contents: string) => {
    clearFeedback()
    let parsed: unknown
    try {
      parsed = JSON.parse(contents)
    } catch {
      setListError('Choose a valid JSON file.')
      return
    }

    try {
      const entries = Array.isArray(parsed) ? parsed : isPlainObject(parsed) ? parsed.hooks : null
      if (!Array.isArray(entries) || entries.length === 0 || entries.length > 32) {
        throw new Error('Choose a hooks.json file containing 1 to 32 hooks.')
      }

      const hooks = entries.map((item: unknown) => {
        if (!isPlainObject(item)) return item
        if (item.script) {
          throw new Error('Import hooks with companion scripts from Repository suggestions.')
        }
        return { ...item, body: item.body ?? item.command, step: item.step ?? (Array.isArray(item.steps) ? item.steps.join(',') : undefined) }
      })
      const problem = validateProjectHooksJson({ hooks })
      if (problem) throw new Error(problem)

      const existing = new Set(projectHooks.map(({ rule }) => rule.name.toLowerCase()))
      const incoming = (hooks as HookJsonItem[]).filter((hook) => !existing.has(hook.name.trim().toLowerCase()))
      if (incoming.length === 0) {
        setListStatus('These hooks are already in the project.')
        return
      }

      await applyJson({ hooks: [...jsonValue.hooks, ...incoming] })
      setListStatus(`Imported ${incoming.length} of ${hooks.length} hooks for review. Trust and enable each hook to apply it.`)
    } catch (error) {
      setListError(error instanceof Error ? error.message : 'Could not import hooks.json.')
    }
  }

  const handleRefresh = () => {
    void load()
    setSuggestionsRefreshKey((value) => value + 1)
    setSyncToken((value) => value + 1)
  }

  return (
    <>
      <ProjectSettingsSplit
        editor={
          <ProjectJsonEditor
            title="Hooks JSON"
            description="Edit project hook definitions directly and apply to update this project."
            hint="New or updated hooks stay disabled until you review and trust them. Global defaults, skills, and MCP tools are preserved."
            value={jsonValue}
            busy={busy}
            syncToken={syncToken + externalRefreshKey}
            schemaDef="hooksManifest"
            validateWithSchema={validateHooksEditorWithSchema}
            validate={validateProjectHooksJson}
            onApply={applyJson}
          />
        }
      >
        <Card as="section" aria-label="Hooks" padding="none">
          <CardHeader>
            <div className="flex flex-col gap-0.5">
              <CardTitle serif>Hooks</CardTitle>
              <p className="text-ui text-muted-foreground">
                Run provider-agnostic lifecycle commands for this project. Shared hooks across all projects live in Settings → Global defaults.
              </p>
            </div>
            <div className="flex flex-wrap justify-end gap-2">
              <RuleImportButton label="Import hooks.json" accept=".json" disabled={busy || !data} onRead={importHooks} onError={setListError} />
              <Button variant="icon" aria-label="Refresh hooks" disabled={busy} onClick={handleRefresh}>
                <RefreshCw aria-hidden="true" className="size-4" />
              </Button>
            </div>
          </CardHeader>

          <div className="@container flex flex-col gap-4 p-4 text-ui">
            <RepositorySuggestionsSection
              projectId={projectId}
              categories={HOOK_SUGGESTION_CATEGORIES}
              refreshKey={suggestionsRefreshKey + externalRefreshKey}
              onTrusted={handleSuggestionTrusted}
            />

            <BuiltInHooks projectId={projectId} hooks={data?.builtIn ?? []} />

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
                        ...(nextEvent.startsWith('BeforeWorker') ? { step: 'implement', steps: ['implement'], repoRoot: false } : {}),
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
                    <select
                      disabled={draft.event.startsWith('BeforeWorker')}
                      value={draft.step}
                      onChange={(e) => updateDraft({ step: e.target.value, steps: [e.target.value] })}
                      className={FIELD_INPUT_CLASS}
                    >
                      <option value="*">All steps</option>
                      {hasCustomStep && (
                        <option value={draft.step}>{formatStepScope(draft.steps, draft.step)}</option>
                      )}
                      {WORKFLOW_STEP_OPTIONS.map((option) => (
                        <option key={option.value} value={option.value}>
                          {option.label}
                        </option>
                      ))}
                    </select>
                  </Field>
                </div>
                <HookScope rule={draft} change={updateDraft} />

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
                  <label className={`inline-flex items-center gap-2 text-ui ${canBlock ? 'text-foreground' : 'text-muted-foreground'}`}>
                    <input
                      type="checkbox"
                      className="settings-switch"
                      checked={canBlock ? draft.blocking : false}
                      disabled={!canBlock}
                      onChange={(e) => updateDraft({ blocking: e.target.checked })}
                    />
                    <span>Blocking</span>
                  </label>

                  <label className="inline-flex items-center gap-2 text-ui text-foreground">
                    <input type="checkbox" className="settings-switch" disabled={draft.event.startsWith('BeforeWorker')} checked={draft.repoRoot} onChange={(e) => updateDraft({ repoRoot: e.target.checked })} />
                    <span>Run from repository root</span>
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
                    className="w-full rounded-input border border-field bg-card p-3 font-mono text-code text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50"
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

              <FormFeedback error={formError} status={formStatus} />
            </form>

            <FormFeedback error={listError} status={listStatus} />

            {data && hooks.length === 0 && <p className="text-ui text-muted-foreground">No hooks configured yet.</p>}

            {hooks.length > 0 && (
              <div aria-label="Configured hooks" className="flex flex-col gap-2.5">
                {hooks.map((entry) => {
                  const isGlobal = entry.rule.global

                  return (
                    <AgentItemRow
                      key={`${entry.id}-${entry.version}`}
                      entry={entry}
                      overridesGlobalName={findGlobalOverrideName(entry, hooks)}
                      readOnlyNotice={isGlobal ? 'Inherited from Settings → Global defaults.' : undefined}
                      busy={busy}
                      onTrust={isGlobal ? undefined : () => void runAction(entry, 'trust')}
                      onDisable={isGlobal ? undefined : () => void runAction(entry, 'disable')}
                      onEdit={
                        isGlobal
                          ? undefined
                          : () => {
                              setDraft({ ...entry.rule, global: false })
                              setEditing(true)
                              setFormError(null)
                              setFormStatus(null)
                            }
                      }
                      onCopy={() => setCopyTarget(entry)}
                      onPromote={isGlobal ? undefined : () => void handlePromote(entry)}
                      onDelete={isGlobal ? undefined : () => void runAction(entry, 'delete')}
                    />
                  )
                })}
              </div>
            )}

            <section aria-label="Hook runs" className="flex flex-col gap-2 border-t border-border pt-4">
              <h3 className="text-ui font-semibold text-muted-foreground">Recent hook runs</h3>
              {(!data || data.runs.length === 0) && <p className="text-ui text-muted-foreground">No hook runs recorded yet.</p>}
              {data?.runs.map((run, index) => (
                <details key={`${run.name}-${run.at}-${index}`} className="rounded-card border border-border bg-surface p-3">
                  <summary className="cursor-pointer text-ui">
                    {run.name} · {run.event} · {run.status} · {new Date(run.at).toLocaleString()}
                  </summary>
                  <pre className="mt-2 whitespace-pre-wrap rounded-input bg-muted p-2 font-mono text-code">{run.output}</pre>
                </details>
              ))}
            </section>
          </div>
        </Card>
      </ProjectSettingsSplit>

      <CopyRuleDialog
        open={copyTarget !== null}
        ruleId={copyTarget?.id ?? ''}
        ruleName={copyTarget?.rule.name ?? ''}
        ruleKind="hook"
        ruleSteps={copyTarget?.rule.steps ?? copyTarget?.rule.step}
        excludeProjectId={copyTarget?.rule.global ? undefined : projectId}
        onClose={() => setCopyTarget(null)}
        onCopied={handleCopied}
      />
    </>
  )
}
