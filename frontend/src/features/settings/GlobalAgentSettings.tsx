import { HookScope } from './agent/HookScope'
import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { BookMarked, FolderGit2, RefreshCw, Webhook } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../shared/ui'
import { apiErrorMessage } from '../../lib/api'
import { AgentItemRow } from './agent/AgentItemRow'
import { CopyRuleDialog } from './agent/CopyRuleDialog'
import { FormFeedback } from '../../shared/ui/FormFeedback'
import {
  AGENT_WORKFLOW_STEP_OPTIONS,
  DEFAULT_HOOK_EVENTS,
  SKILL_PROVIDERS,
  WORKFLOW_STEP_OPTIONS,
  actGlobalRule,
  createInitialRule,
  fetchGlobalAgentConfig,
  formatProviderScope,
  formatStepScope,
  saveGlobalRule,
  type AutomationRule,
  type CopyRuleResponse,
  type GlobalAgentConfigResponse,
  type GlobalRuleEntry,
} from './agent/automationApi'

function createGlobalDraft(kind: 'skill' | 'hook'): AutomationRule {
  return {
    ...createInitialRule(kind),
    global: true,
  }
}

/**
 * Settings -> Global defaults: manages global skills and lifecycle hooks inherited by every project,
 * shows live cross-project usage and override indicators, and supports untrusted copy to specific projects.
 */
export function GlobalAgentSettings() {
  const [data, setData] = useState<GlobalAgentConfigResponse | null>(null)
  const [skillDraft, setSkillDraft] = useState<AutomationRule>(() => createGlobalDraft('skill'))
  const [editingSkill, setEditingSkill] = useState(false)
  const [hookDraft, setHookDraft] = useState<AutomationRule>(() => createGlobalDraft('hook'))
  const [editingHook, setEditingHook] = useState(false)
  const [busy, setBusy] = useState(false)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [skillFormError, setSkillFormError] = useState<string | null>(null)
  const [skillFormStatus, setSkillFormStatus] = useState<string | null>(null)
  const [skillListError, setSkillListError] = useState<string | null>(null)
  const [skillListStatus, setSkillListStatus] = useState<string | null>(null)
  const [hookFormError, setHookFormError] = useState<string | null>(null)
  const [hookFormStatus, setHookFormStatus] = useState<string | null>(null)
  const [hookListError, setHookListError] = useState<string | null>(null)
  const [hookListStatus, setHookListStatus] = useState<string | null>(null)
  const [copyTarget, setCopyTarget] = useState<GlobalRuleEntry | null>(null)

  const clearFeedback = () => {
    setSkillFormError(null)
    setSkillFormStatus(null)
    setSkillListError(null)
    setSkillListStatus(null)
    setHookFormError(null)
    setHookFormStatus(null)
    setHookListError(null)
    setHookListStatus(null)
  }

  const load = useCallback(
    () =>
      fetchGlobalAgentConfig()
        .then((next) => {
          setData(next)
          setLoadError(null)
        })
        .catch((e: unknown) => setLoadError(apiErrorMessage(e, 'Could not load global defaults.'))),
    [],
  )

  useEffect(() => {
    void load()
  }, [load])

  const eventOptions = useMemo(() => {
    const base = data?.events.length ? data.events : [...DEFAULT_HOOK_EVENTS]

    if (!base.includes(hookDraft.event)) {
      return [hookDraft.event, ...base]
    }

    return base
  }, [data, hookDraft.event])

  const canBlock = hookDraft.event.startsWith('Before')

  const updateSkillDraft = (change: Partial<AutomationRule>) => setSkillDraft((prev) => ({ ...prev, ...change, global: true }))

  const resetSkillDraft = () => {
    setSkillDraft(createGlobalDraft('skill'))
    setEditingSkill(false)
  }

  const updateHookDraft = (change: Partial<AutomationRule>) => setHookDraft((prev) => ({ ...prev, ...change, global: true }))

  const resetHookDraft = () => {
    setHookDraft(createGlobalDraft('hook'))
    setEditingHook(false)
  }

  const submitSkill = async (event: FormEvent) => {
    event.preventDefault()

    if (!skillDraft.name.trim() || !skillDraft.body.trim()) {
      return
    }

    setBusy(true)
    clearFeedback()

    try {
      await saveGlobalRule({
        ...skillDraft,
        kind: 'skill',
        name: skillDraft.name.trim(),
        global: true,
      })
      resetSkillDraft()
      setData(await fetchGlobalAgentConfig())
      setSkillFormStatus('Saved global skill for review (disabled until trusted).')
    } catch (e) {
      setSkillFormError(apiErrorMessage(e, 'Could not save the global skill.'))
    } finally {
      setBusy(false)
    }
  }

  const submitHook = async (event: FormEvent) => {
    event.preventDefault()

    if (!hookDraft.name.trim() || !hookDraft.body.trim()) {
      return
    }

    setBusy(true)
    clearFeedback()

    try {
      await saveGlobalRule({
        ...hookDraft,
        kind: 'hook',
        name: hookDraft.name.trim(),
        global: true,
        blocking: hookDraft.event.startsWith('Before') ? hookDraft.blocking : false,
      })
      resetHookDraft()
      setData(await fetchGlobalAgentConfig())
      setHookFormStatus('Saved global hook for review (disabled until trusted).')
    } catch (e) {
      setHookFormError(apiErrorMessage(e, 'Could not save the global hook.'))
    } finally {
      setBusy(false)
    }
  }

  const runAction = async (entry: GlobalRuleEntry, action: 'trust' | 'disable' | 'delete') => {
    if (action === 'delete' && !window.confirm(`Delete global ${entry.rule.kind} ${entry.rule.name}?`)) {
      return
    }

    setBusy(true)
    clearFeedback()

    try {
      const updated = await actGlobalRule(entry, action)
      setData(updated)
    } catch (e) {
      const message = apiErrorMessage(e, `Could not update global ${entry.rule.kind}.`)

      if (entry.rule.kind === 'hook') {
        setHookListError(message)
      } else {
        setSkillListError(message)
      }
    } finally {
      setBusy(false)
    }
  }

  const handleCopied = (result: CopyRuleResponse, targetProjectNames: string[]) => {
    const count = result.copied.length > 0 ? result.copied.length : targetProjectNames.length
    const message = `Copied to ${count} ${count === 1 ? 'project' : 'projects'} as disabled and untrusted.`
    clearFeedback()

    if (copyTarget?.rule.kind === 'hook') {
      setHookListStatus(message)
    } else {
      setSkillListStatus(message)
    }

    void load()
  }

  const projectCount = data?.projects.length ?? 0
  const skillCount = data?.skills.length ?? 0
  const hookCount = data?.hooks.length ?? 0
  const hasCustomSkillStep =
    skillDraft.step !== '*' && !AGENT_WORKFLOW_STEP_OPTIONS.some((option) => option.value === skillDraft.step)
  const hasCustomSkillProvider =
    !SKILL_PROVIDERS.some((option) => option.value === skillDraft.provider)
  const hasCustomHookStep =
    hookDraft.step !== '*' && !WORKFLOW_STEP_OPTIONS.some((option) => option.value === hookDraft.step)

  return (
    <div className="flex flex-col gap-5">
      <Card as="section" aria-label="Global defaults" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Global defaults</CardTitle>
            <p className="text-ui text-muted-foreground">
              Manage default skills and lifecycle hooks inherited by all projects. Project rules with the same name override global defaults.
            </p>
          </div>
          <Button variant="secondary" disabled={busy} onClick={() => void load()}>
            <RefreshCw aria-hidden="true" className="size-4" />
            Refresh
          </Button>
        </CardHeader>

        <div className="flex flex-col gap-3 p-4">
          {data && (
            <div className="flex flex-wrap items-center gap-2">
              <Chip icon={FolderGit2}>
                {projectCount} {projectCount === 1 ? 'project' : 'projects'}
              </Chip>
              <Chip icon={BookMarked}>
                {skillCount} global {skillCount === 1 ? 'skill' : 'skills'}
              </Chip>
              <Chip icon={Webhook}>
                {hookCount} global {hookCount === 1 ? 'hook' : 'hooks'}
              </Chip>
            </div>
          )}

          {data && data.projects.length === 0 && (
            <p className="text-ui text-muted-foreground">
              No projects configured yet. Trusted global defaults will apply automatically once you add a project.
            </p>
          )}

          <FormFeedback error={loadError} />
        </div>
      </Card>

      <Card as="section" aria-label="Global skills" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Global skills</CardTitle>
            <p className="text-ui text-muted-foreground">
              Shared SKILL.md instructions exposed to agents across every project unless overridden locally.
            </p>
          </div>
        </CardHeader>

        <div className="@container flex flex-col gap-4 p-4">
          <form
            onSubmit={(e) => void submitSkill(e)}
            aria-label="Global skill form"
            className="flex flex-col gap-3 rounded-card border border-border bg-surface p-3.5"
          >
            <div className="grid gap-3 @[480px]:grid-cols-3">
              <Field id="global-skill-name" label="Name" className="min-w-0">
                <input
                  value={skillDraft.name}
                  placeholder="my-skill"
                  disabled={busy}
                  onChange={(e) => updateSkillDraft({ name: e.target.value })}
                  className={FIELD_INPUT_CLASS}
                />
              </Field>
              <Field id="global-skill-step" label="Step" className="min-w-0">
                <select
                  value={skillDraft.step}
                  disabled={busy}
                  onChange={(e) => updateSkillDraft({ step: e.target.value, steps: [e.target.value] })}
                  className={FIELD_INPUT_CLASS}
                >
                  <option value="*">All steps</option>
                  {hasCustomSkillStep && (
                    <option value={skillDraft.step}>{formatStepScope(skillDraft.steps, skillDraft.step)}</option>
                  )}
                  {AGENT_WORKFLOW_STEP_OPTIONS.map((option) => (
                    <option key={option.value} value={option.value}>
                      {option.label}
                    </option>
                  ))}
                </select>
              </Field>
              <Field id="global-skill-provider" label="Provider" className="min-w-0">
                <select
                  value={skillDraft.provider}
                  disabled={busy}
                  onChange={(e) => updateSkillDraft({ provider: e.target.value, providers: [e.target.value] })}
                  className={FIELD_INPUT_CLASS}
                >
                  {hasCustomSkillProvider && (
                    <option value={skillDraft.provider}>{formatProviderScope(skillDraft.providers, skillDraft.provider)}</option>
                  )}
                  {SKILL_PROVIDERS.map((provider) => (
                    <option key={provider.value} value={provider.value}>
                      {provider.label}
                    </option>
                  ))}
                </select>
              </Field>
            </div>

            <div className="flex flex-wrap items-center gap-4">
              <label className="inline-flex min-w-0 max-w-full flex-wrap items-center gap-2 text-ui text-muted-foreground">
                <span>Import SKILL.md</span>
                <input
                  type="file"
                  accept=".md"
                  disabled={busy}
                  className="max-w-full text-ui"
                  onChange={async (e) => {
                    const file = e.target.files?.[0]

                    if (file && file.size <= 64000) {
                      updateSkillDraft({ body: await file.text() })
                    }
                  }}
                />
              </label>
            </div>

            <Field id="global-skill-body" label="Skill instructions / SKILL.md">
              <textarea
                rows={5}
                disabled={busy}
                placeholder="# Skill instructions"
                value={skillDraft.body}
                onChange={(e) => updateSkillDraft({ body: e.target.value })}
                className="w-full rounded-input border border-field bg-card p-3 font-mono text-code text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50"
              />
            </Field>

            <div className="flex flex-wrap items-center gap-2">
              <Button type="submit" variant="primary" disabled={busy || !skillDraft.name.trim() || !skillDraft.body.trim()}>
                Save for review
              </Button>
              {editingSkill && (
                <Button variant="secondary" disabled={busy} onClick={resetSkillDraft}>
                  Cancel
                </Button>
              )}
            </div>

            <FormFeedback error={skillFormError} status={skillFormStatus} />
          </form>

          <FormFeedback error={skillListError} status={skillListStatus} />

          {data && data.skills.length === 0 && <p className="text-ui text-muted-foreground">No global skills configured yet.</p>}

          {data && data.skills.length > 0 && (
            <div aria-label="Configured global skills" className="flex flex-col gap-2.5">
              {data.skills.map((entry) => (
                <AgentItemRow
                  key={`${entry.id}-${entry.version}`}
                  entry={entry}
                  overridesGlobalName={null}
                  usedBy={entry.usedBy}
                  overriddenBy={entry.overriddenBy}
                  busy={busy}
                  onTrust={() => void runAction(entry, 'trust')}
                  onDisable={() => void runAction(entry, 'disable')}
                  onEdit={() => {
                    setSkillDraft({ ...entry.rule, global: true })
                    setEditingSkill(true)
                    setSkillFormError(null)
                    setSkillFormStatus(null)
                  }}
                  onCopy={() => setCopyTarget(entry)}
                  onDelete={() => void runAction(entry, 'delete')}
                />
              ))}
            </div>
          )}
        </div>
      </Card>

      <Card as="section" aria-label="Global hooks" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Global hooks</CardTitle>
            <p className="text-ui text-muted-foreground">
              Provider-agnostic lifecycle commands inherited by all projects. Every global hook requires review and trust before running.
            </p>
          </div>
        </CardHeader>

        <div className="@container flex flex-col gap-4 p-4 text-ui">
          <form
            onSubmit={(e) => void submitHook(e)}
            aria-label="Global hook form"
            className="flex flex-col gap-3 rounded-card border border-border bg-surface p-3.5"
          >
            <fieldset disabled={busy} className="flex min-w-0 flex-col gap-3">
              <div className="grid gap-3 @[480px]:grid-cols-3">
                <Field id="global-hook-name" label="Name" className="min-w-0">
                  <input
                    value={hookDraft.name}
                    placeholder="check-status"
                    onChange={(e) => updateHookDraft({ name: e.target.value })}
                    className={FIELD_INPUT_CLASS}
                  />
                </Field>
                <Field id="global-hook-event" label="Event" className="min-w-0">
                  <select
                    value={hookDraft.event}
                    onChange={(e) => {
                      const nextEvent = e.target.value
                      updateHookDraft({
                        event: nextEvent,
                        ...(nextEvent.startsWith('BeforeWorker') ? { step: 'implement', steps: ['implement'], repoRoot: false } : {}),
                        blocking: nextEvent.startsWith('Before') ? hookDraft.blocking : false,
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
                <Field id="global-hook-step" label="Step" className="min-w-0">
                  <select
                    disabled={hookDraft.event.startsWith('BeforeWorker')}
                      value={hookDraft.step}
                    onChange={(e) => updateHookDraft({ step: e.target.value, steps: [e.target.value] })}
                    className={FIELD_INPUT_CLASS}
                  >
                    <option value="*">All steps</option>
                    {hasCustomHookStep && (
                      <option value={hookDraft.step}>{formatStepScope(hookDraft.steps, hookDraft.step)}</option>
                    )}
                    {WORKFLOW_STEP_OPTIONS.map((option) => (
                      <option key={option.value} value={option.value}>
                        {option.label}
                      </option>
                    ))}
                  </select>
                </Field>
              </div>
              <HookScope rule={hookDraft} change={updateHookDraft} />

              <div className="grid gap-3 @[480px]:grid-cols-2">
                <Field id="global-hook-order" label="Order" className="min-w-0">
                  <input
                    type="number"
                    min={0}
                    max={999}
                    value={hookDraft.order}
                    onChange={(e) => updateHookDraft({ order: Number(e.target.value) })}
                    className={FIELD_INPUT_CLASS}
                  />
                </Field>
                <Field id="global-hook-timeout" label="Timeout (s)" className="min-w-0">
                  <input
                    type="number"
                    min={1}
                    max={300}
                    value={hookDraft.timeout}
                    onChange={(e) => updateHookDraft({ timeout: Number(e.target.value) })}
                    className={FIELD_INPUT_CLASS}
                  />
                </Field>
              </div>

              <div className="flex flex-wrap items-center gap-4">
                <label className={`inline-flex items-center gap-2 text-ui ${canBlock ? 'text-foreground' : 'text-muted-foreground'}`}>
                  <input
                    type="checkbox"
                    checked={canBlock ? hookDraft.blocking : false}
                    disabled={!canBlock}
                    onChange={(e) => updateHookDraft({ blocking: e.target.checked })}
                  />
                  <span>Blocking</span>
                </label>

                <label className="inline-flex items-center gap-2 text-ui text-foreground">
                  <input type="checkbox" disabled={hookDraft.event.startsWith('BeforeWorker')} checked={hookDraft.repoRoot} onChange={(e) => updateHookDraft({ repoRoot: e.target.checked })} />
                  <span>Run from repository root</span>
                </label>
              </div>

              <Field
                id="global-hook-body"
                label="Command / script"
                hint="Single command only: echo, dir, ver, Git status/diff/log/rev-parse, and dotnet build/test/format."
              >
                <textarea
                  rows={2}
                  placeholder="git status --short"
                  value={hookDraft.body}
                  onChange={(e) => updateHookDraft({ body: e.target.value })}
                  className="w-full rounded-input border border-field bg-card p-3 font-mono text-code text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50"
                />
              </Field>
            </fieldset>

            <div className="flex flex-wrap items-center gap-2">
              <Button type="submit" variant="primary" disabled={busy || !hookDraft.name.trim() || !hookDraft.body.trim()}>
                Save for review
              </Button>
              {editingHook && (
                <Button variant="secondary" disabled={busy} onClick={resetHookDraft}>
                  Cancel
                </Button>
              )}
            </div>

            <FormFeedback error={hookFormError} status={hookFormStatus} />
          </form>

          <FormFeedback error={hookListError} status={hookListStatus} />

          {data && data.hooks.length === 0 && <p className="text-ui text-muted-foreground">No global hooks configured yet.</p>}

          {data && data.hooks.length > 0 && (
            <div aria-label="Configured global hooks" className="flex flex-col gap-2.5">
              {data.hooks.map((entry) => (
                <AgentItemRow
                  key={`${entry.id}-${entry.version}`}
                  entry={entry}
                  overridesGlobalName={null}
                  usedBy={entry.usedBy}
                  overriddenBy={entry.overriddenBy}
                  busy={busy}
                  onTrust={() => void runAction(entry, 'trust')}
                  onDisable={() => void runAction(entry, 'disable')}
                  onEdit={() => {
                    setHookDraft({ ...entry.rule, global: true })
                    setEditingHook(true)
                    setHookFormError(null)
                    setHookFormStatus(null)
                  }}
                  onCopy={() => setCopyTarget(entry)}
                  onDelete={() => void runAction(entry, 'delete')}
                />
              ))}
            </div>
          )}
        </div>
      </Card>

      <CopyRuleDialog
        open={copyTarget !== null}
        ruleId={copyTarget?.id ?? ''}
        ruleName={copyTarget?.rule.name ?? ''}
        ruleKind={copyTarget?.rule.kind === 'hook' ? 'hook' : 'skill'}
        ruleSteps={copyTarget?.rule.steps ?? copyTarget?.rule.step}
        ruleProviders={copyTarget?.rule.providers ?? copyTarget?.rule.provider}
        projects={data?.projects ?? []}
        onClose={() => setCopyTarget(null)}
        onCopied={handleCopied}
      />
    </div>
  )
}
