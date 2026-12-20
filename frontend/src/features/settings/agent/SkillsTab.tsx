import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { RefreshCw } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS, Field } from '../../../shared/ui'
import { apiErrorMessage } from '../../../lib/api'
import { ProjectJsonEditor, ProjectSettingsSplit } from '../ProjectJsonEditor'
import { AgentItemRow } from './AgentItemRow'
import { CopyRuleDialog } from './CopyRuleDialog'
import { FormFeedback } from '../../../shared/ui/FormFeedback'
import { RepositorySuggestionsSection } from './RepositorySuggestionsSection'
import {
  AGENT_WORKFLOW_STEP_OPTIONS,
  SKILL_PROVIDERS,
  actAutomationRule,
  applyScopedAutomationRules,
  createInitialRule,
  fetchAutomation,
  findGlobalOverrideName,
  formatProviderScope,
  formatStepScope,
  promoteAgentRule,
  saveAutomationRule,
  serializeSkill,
  skillFromJson,
  validateSkillsJson,
  type AutomationEntry,
  type AutomationOverview,
  type AutomationRule,
  type CopyRuleResponse,
  type SkillsJson,
} from './automationApi'
import { validateSkillsEditorWithSchema } from './manifestSchema'

const SKILL_SUGGESTION_CATEGORIES = ['skills'] as const

function validateProjectSkillsJson(parsed: unknown): string | null {
  const baseError = validateSkillsJson(parsed)

  if (baseError) {
    return baseError
  }

  const payload = parsed as SkillsJson

  for (let i = 0; i < payload.skills.length; i += 1) {
    if (payload.skills[i]?.global === true) {
      return `skills[${i}].global cannot be true here. Manage global skills in Settings -> Global defaults.`
    }
  }

  return null
}

/** Settings -> AI agent -> Skills: project SKILL.md rules (plus read-only inherited global defaults) with live Skills JSON editor. */
export function SkillsTab({ projectId, externalRefreshKey = 0 }: { projectId: string; externalRefreshKey?: number }) {
  const [data, setData] = useState<AutomationOverview | null>(null)
  const [draft, setDraft] = useState<AutomationRule>(() => createInitialRule('skill'))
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
        .catch((e: unknown) => setListError(apiErrorMessage(e, 'Could not load skills.'))),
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

  const skills = useMemo(() => (data?.rules ?? []).filter((entry) => entry.rule.kind === 'skill'), [data])
  const projectSkills = useMemo(() => skills.filter((entry) => !entry.rule.global), [skills])

  const updateDraft = (change: Partial<AutomationRule>) => setDraft((prev) => ({ ...prev, ...change }))

  const resetDraft = () => {
    setDraft(createInitialRule('skill'))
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
        kind: 'skill',
        name: draft.name.trim(),
        global: false,
      })
      resetDraft()
      await refreshAfterMutation()
      setFormStatus('Saved skill for review (disabled until trusted).')
    } catch (e) {
      setFormError(apiErrorMessage(e, 'Could not save the skill.'))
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
      setListError(apiErrorMessage(e, 'Could not update the skill.'))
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
      setListError(apiErrorMessage(e, 'Could not promote the skill to Global defaults.'))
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

  const jsonValue = useMemo<SkillsJson>(
    () => ({
      skills: projectSkills.map((entry) => serializeSkill(entry.rule)),
    }),
    [projectSkills],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as SkillsJson
    const desired = payload.skills.map((item) => ({ ...skillFromJson(item), global: false }))

    setBusy(true)
    clearFeedback()

    try {
      await applyScopedAutomationRules(projectId, 'skill', projectSkills, desired)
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

  const handleRefresh = () => {
    void load()
    setSuggestionsRefreshKey((value) => value + 1)
    setSyncToken((value) => value + 1)
  }

  const hasCustomStep =
    draft.step !== '*' && !AGENT_WORKFLOW_STEP_OPTIONS.some((option) => option.value === draft.step)
  const hasCustomProvider = !SKILL_PROVIDERS.some((option) => option.value === draft.provider)

  return (
    <>
      <ProjectSettingsSplit
        editor={
          <ProjectJsonEditor
            title="Skills JSON"
            description="Edit project skill definitions directly and apply to update this project."
            hint="New or updated skills stay disabled until you review and trust them. Global defaults, hooks, and MCP tools are preserved."
            value={jsonValue}
            busy={busy}
            syncToken={syncToken + externalRefreshKey}
            schemaDef="skillFrontmatter"
            validateWithSchema={validateSkillsEditorWithSchema}
            validate={validateProjectSkillsJson}
            onApply={applyJson}
          />
        }
      >
        <Card as="section" aria-label="Skills" padding="none">
          <CardHeader>
            <div className="flex flex-col gap-0.5">
              <CardTitle serif>Skills</CardTitle>
              <p className="text-[13px] text-muted-foreground">
                Manage reusable SKILL.md instructions for this project. Shared skills across all projects live in Settings → Global defaults.
              </p>
            </div>
            <Button variant="secondary" disabled={busy} onClick={handleRefresh}>
              <RefreshCw aria-hidden="true" className="size-4" />
              Refresh
            </Button>
          </CardHeader>

          <div className="@container flex flex-col gap-4 p-4">
            <RepositorySuggestionsSection
              projectId={projectId}
              categories={SKILL_SUGGESTION_CATEGORIES}
              refreshKey={suggestionsRefreshKey + externalRefreshKey}
              onTrusted={handleSuggestionTrusted}
            />

            <form onSubmit={(e) => void submit(e)} aria-label="Skill form" className="flex flex-col gap-3 rounded-card border border-border bg-surface p-3.5">
              <div className="grid gap-3 @[480px]:grid-cols-3">
                <Field id="settings-skill-name" label="Name" className="min-w-0">
                  <input
                    value={draft.name}
                    placeholder="my-skill"
                    disabled={busy}
                    onChange={(e) => updateDraft({ name: e.target.value })}
                    className={FIELD_INPUT_CLASS}
                  />
                </Field>
                <Field id="settings-skill-step" label="Step" className="min-w-0">
                  <select
                    value={draft.step}
                    disabled={busy}
                    onChange={(e) => updateDraft({ step: e.target.value, steps: [e.target.value] })}
                    className={FIELD_INPUT_CLASS}
                  >
                    <option value="*">All steps</option>
                    {hasCustomStep && (
                      <option value={draft.step}>{formatStepScope(draft.steps, draft.step)}</option>
                    )}
                    {AGENT_WORKFLOW_STEP_OPTIONS.map((option) => (
                      <option key={option.value} value={option.value}>
                        {option.label}
                      </option>
                    ))}
                  </select>
                </Field>
                <Field id="settings-skill-provider" label="Provider" className="min-w-0">
                  <select
                    value={draft.provider}
                    disabled={busy}
                    onChange={(e) => updateDraft({ provider: e.target.value, providers: [e.target.value] })}
                    className={FIELD_INPUT_CLASS}
                  >
                    {hasCustomProvider && (
                      <option value={draft.provider}>{formatProviderScope(draft.providers, draft.provider)}</option>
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
                <label className="inline-flex min-w-0 max-w-full flex-wrap items-center gap-2 text-[13px] text-muted-foreground">
                  <span>Import SKILL.md</span>
                  <input
                    type="file"
                    accept=".md"
                    disabled={busy}
                    className="max-w-full text-[13px]"
                    onChange={async (e) => {
                      const file = e.target.files?.[0]

                      if (file && file.size <= 64000) {
                        updateDraft({ body: await file.text() })
                      }
                    }}
                  />
                </label>
              </div>

              <Field id="settings-skill-body" label="Skill instructions / SKILL.md">
                <textarea
                  rows={6}
                  disabled={busy}
                  placeholder="# Skill instructions"
                  value={draft.body}
                  onChange={(e) => updateDraft({ body: e.target.value })}
                  className="w-full rounded-input border border-input bg-card p-3 font-mono text-[12.5px] text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50"
                />
              </Field>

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

            {data && skills.length === 0 && <p className="text-[14px] text-muted-foreground">No skills configured yet.</p>}

            {skills.length > 0 && (
              <div aria-label="Configured skills" className="flex flex-col gap-2.5">
                {skills.map((entry) => {
                  const isGlobal = entry.rule.global

                  return (
                    <AgentItemRow
                      key={`${entry.id}-${entry.version}`}
                      entry={entry}
                      overridesGlobalName={findGlobalOverrideName(entry, skills)}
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
          </div>
        </Card>
      </ProjectSettingsSplit>

      <CopyRuleDialog
        open={copyTarget !== null}
        ruleId={copyTarget?.id ?? ''}
        ruleName={copyTarget?.rule.name ?? ''}
        ruleKind="skill"
        ruleSteps={copyTarget?.rule.steps ?? copyTarget?.rule.step}
        ruleProviders={copyTarget?.rule.providers ?? copyTarget?.rule.provider}
        excludeProjectId={copyTarget?.rule.global ? undefined : projectId}
        onClose={() => setCopyTarget(null)}
        onCopied={handleCopied}
      />
    </>
  )
}
