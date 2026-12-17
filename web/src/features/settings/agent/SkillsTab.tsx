import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { RefreshCw, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS, Field } from '../../../components'
import { apiErrorMessage } from '../../../lib/api'
import { ProjectJsonEditor, ProjectSettingsSplit } from '../ProjectJsonEditor'
import { AgentItemRow } from './AgentItemRow'
import { RepositorySuggestionsSection } from './RepositorySuggestionsSection'
import {
  SKILL_PROVIDERS,
  WORKFLOW_STEPS,
  actAutomationRule,
  applyScopedAutomationRules,
  createInitialRule,
  fetchAutomation,
  findGlobalOverrideName,
  saveAutomationRule,
  serializeSkill,
  skillFromJson,
  validateSkillsJson,
  type AutomationEntry,
  type AutomationOverview,
  type AutomationRule,
  type SkillsJson,
} from './automationApi'
import { validateSkillsEditorWithSchema } from './manifestSchema'

const SKILL_SUGGESTION_CATEGORIES = ['skills'] as const

/** Settings -> AI agent -> Skills: project and global SKILL.md rules with live Skills JSON editor. */
export function SkillsTab({ projectId, externalRefreshKey = 0 }: { projectId: string; externalRefreshKey?: number }) {
  const [data, setData] = useState<AutomationOverview | null>(null)
  const [draft, setDraft] = useState<AutomationRule>(() => createInitialRule('skill'))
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
        .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load skills.'))),
    [projectId],
  )

  useEffect(() => {
    void load()
  }, [load])

  const skills = useMemo(() => (data?.rules ?? []).filter((entry) => entry.rule.kind === 'skill'), [data])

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
    setError(null)

    try {
      await saveAutomationRule(projectId, {
        ...draft,
        kind: 'skill',
        name: draft.name.trim(),
      })
      resetDraft()
      setData(await fetchAutomation(projectId))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save the skill.'))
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
      setError(apiErrorMessage(e, 'Could not update the skill.'))
    } finally {
      setBusy(false)
    }
  }

  const jsonValue = useMemo<SkillsJson>(
    () => ({
      skills: skills.map((entry) => serializeSkill(entry.rule)),
    }),
    [skills],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as SkillsJson
    const desired = payload.skills.map(skillFromJson)

    setBusy(true)
    setError(null)

    try {
      await applyScopedAutomationRules(projectId, 'skill', data?.rules ?? [], desired)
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
          title="Skills JSON"
          description="Edit skill definitions directly and apply to update this project."
          hint="New or updated skills stay disabled until you review and trust them. Hooks and MCP tools are preserved."
          value={jsonValue}
          busy={busy}
          schemaDef="skillFrontmatter"
          validateWithSchema={validateSkillsEditorWithSchema}
          validate={validateSkillsJson}
          onApply={applyJson}
        />
      }
    >
      <Card as="section" aria-label="Skills" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <CardTitle serif>Skills</CardTitle>
            <p className="text-[13px] text-muted-foreground">
              Manage reusable SKILL.md instructions exposed to agents via step briefs and the MCP skill catalog.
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
            onTrusted={load}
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
                  onChange={(e) => updateDraft({ step: e.target.value })}
                  className={FIELD_INPUT_CLASS}
                >
                  <option value="*">All steps</option>
                  {WORKFLOW_STEPS.map((step) => (
                    <option key={step} value={step}>
                      {step}
                    </option>
                  ))}
                </select>
              </Field>
              <Field id="settings-skill-provider" label="Provider" className="min-w-0">
                <select
                  value={draft.provider}
                  disabled={busy}
                  onChange={(e) => updateDraft({ provider: e.target.value })}
                  className={FIELD_INPUT_CLASS}
                >
                  {SKILL_PROVIDERS.map((provider) => (
                    <option key={provider.value} value={provider.value}>
                      {provider.label}
                    </option>
                  ))}
                </select>
              </Field>
            </div>

            <div className="flex flex-wrap items-center gap-4">
              <label className="inline-flex items-center gap-2 text-[13px] text-foreground">
                <input
                  type="checkbox"
                  checked={draft.global}
                  disabled={busy}
                  onChange={(e) => updateDraft({ global: e.target.checked })}
                />
                <span>All projects</span>
              </label>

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
          </form>

          {error && (
            <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
              <XCircle aria-hidden="true" className="size-4 shrink-0" />
              <span>{error}</span>
            </p>
          )}

          {data && skills.length === 0 && <p className="text-[14px] text-muted-foreground">No skills configured yet.</p>}

          {skills.length > 0 && (
            <div aria-label="Configured skills" className="flex flex-col gap-2.5">
              {skills.map((entry) => (
                <AgentItemRow
                  key={`${entry.id}-${entry.version}`}
                  entry={entry}
                  overridesGlobalName={findGlobalOverrideName(entry, skills)}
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
        </div>
      </Card>
    </ProjectSettingsSplit>
  )
}
