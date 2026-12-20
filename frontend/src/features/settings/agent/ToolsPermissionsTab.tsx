import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { Bot, CircleOff, Plus, RefreshCw, ShieldCheck, ShieldOff, ShieldX, Trash2, Wrench } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../../shared/ui'
import { FullAccessConfirmDialog } from '../../../shared/ui/FullAccessConfirmDialog'
import { PROVIDER_OPTIONS } from '../../../lib/agentLabels'
import { apiErrorMessage } from '../../../lib/api'
import {
  APPROVAL_MODES,
  defaultApprovalModeFor,
  listProjectApprovalModes,
  setProjectApprovalMode,
  supportedApprovalModesFor,
  type ApprovalMode,
  type ProjectApprovalModes,
} from '../../agents/approvals'
import {
  addPermissionRule,
  listPermissionRules,
  removePermissionRule,
  setBuiltInPermissionRule,
  type BuiltInPermissionRule,
  type PermissionRuleDecision,
  type PermissionRuleKind,
  type PermissionRules,
} from '../../workflow/permissionsApi'
import type { ProviderKind } from '../../providers/providerApi'
import { useRealtimeEvents, type Realtime } from '../../../lib/realtime'
import { ProjectJsonEditor, ProjectSettingsSplit } from '../ProjectJsonEditor'
import { AgentItemRow } from './AgentItemRow'
import { DisableBuiltInRuleDialog } from './DisableBuiltInRuleDialog'
import { FormFeedback } from '../../../shared/ui/FormFeedback'
import { McpToolCatalogGroups } from './McpToolCatalogView'
import { fetchMcpToolCatalog, type AgentConfigPreviewMcpTools } from './OverviewPreviewApi'
import { RepositorySuggestionsSection } from './RepositorySuggestionsSection'
import {
  actAutomationRule,
  applyScopedAutomationRules,
  createInitialRule,
  fetchAutomation,
  isPlainObject,
  mcpToolFromJson,
  saveAutomationRule,
  serializeMcpTool,
  validateMcpToolsList,
  type AutomationEntry,
  type AutomationOverview,
  type AutomationRule,
  type McpToolJsonItem,
} from './automationApi'
import { validateToolsPermissionsEditorWithSchema } from './manifestSchema'

const APPROVAL_EVENTS = ['ApprovalModesChanged'] as const
const PROVIDER_EVENTS = ['ProviderChanged'] as const
const TOOLS_SUGGESTION_CATEGORIES = ['mcp', 'permissions'] as const

interface PermissionJsonRule {
  decision: PermissionRuleDecision
  kind: PermissionRuleKind
  pattern: string
}

interface ToolsPermissionsJson {
  rules: PermissionJsonRule[]
  mcpTools: McpToolJsonItem[]
}

function normalizePermissionRules(r: PermissionRules | null | undefined): PermissionRules {
  return {
    rules: Array.isArray(r?.rules) ? r.rules : [],
    builtIn: {
      alwaysDenied: Array.isArray(r?.builtIn?.alwaysDenied) ? r.builtIn.alwaysDenied : [],
      alwaysAllowed: Array.isArray(r?.builtIn?.alwaysAllowed) ? r.builtIn.alwaysAllowed : [],
      rules: Array.isArray(r?.builtIn?.rules) ? r.builtIn.rules : undefined,
    },
  }
}

function permissionRuleKey(rule: PermissionJsonRule): string {
  return `${rule.decision}\0${rule.kind}\0${rule.pattern.trim()}`
}

function validateToolsPermissionsJson(parsed: unknown): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with "rules" and "mcpTools" arrays.'
  }

  if (!Array.isArray(parsed.rules)) {
    return '"rules" must be an array.'
  }

  for (let i = 0; i < parsed.rules.length; i += 1) {
    const item = parsed.rules[i]

    if (!isPlainObject(item)) {
      return `rules[${i}] must be an object.`
    }

    if (item.decision !== 'allow' && item.decision !== 'deny') {
      return `rules[${i}].decision must be "allow" or "deny".`
    }

    if (item.kind !== 'command' && item.kind !== 'tool') {
      return `rules[${i}].kind must be "command" or "tool".`
    }

    if (typeof item.pattern !== 'string' || item.pattern.trim().length === 0) {
      return `rules[${i}].pattern must be a non-empty string.`
    }
  }

  return validateMcpToolsList(parsed.mcpTools, 'mcpTools')
}

interface ToolsPermissionsTabProps {
  projectId: string
  projectName: string
  realtime?: Realtime | null
  externalRefreshKey?: number
}

/**
 * Settings -> AI agent -> Tools & permissions:
 * 1. Per-project approval defaults per provider (D15, moved from Settings -> Providers)
 * 2. Project read-only MCP tools (D14/D25)
 * 3. Permission rules (D15 built-ins + custom project rules)
 */
export function ToolsPermissionsTab({
  projectId,
  projectName,
  realtime = null,
  externalRefreshKey = 0,
}: ToolsPermissionsTabProps) {
  const [suggestionsRefreshKey, setSuggestionsRefreshKey] = useState(0)
  const [syncToken, setSyncToken] = useState(0)
  const [approvals, setApprovals] = useState<ProjectApprovalModes | null>(null)
  const [savingApproval, setSavingApproval] = useState<ProviderKind | null>(null)
  const [pendingFullAccess, setPendingFullAccess] = useState<ProviderKind | null>(null)
  const [approvalError, setApprovalError] = useState<string | null>(null)

  const [automation, setAutomation] = useState<AutomationOverview | null>(null)
  const [mcpCatalog, setMcpCatalog] = useState<AgentConfigPreviewMcpTools | null>(null)
  const [mcpDraft, setMcpDraft] = useState<AutomationRule>(() => createInitialRule('mcp'))
  const [editingMcp, setEditingMcp] = useState(false)
  const [mcpBusy, setMcpBusy] = useState(false)
  const [mcpFormError, setMcpFormError] = useState<string | null>(null)
  const [mcpFormStatus, setMcpFormStatus] = useState<string | null>(null)
  const [mcpListError, setMcpListError] = useState<string | null>(null)

  const [permissions, setPermissions] = useState<PermissionRules | null>(null)
  const [savingBuiltInId, setSavingBuiltInId] = useState<string | null>(null)
  const [pendingDisableRule, setPendingDisableRule] = useState<BuiltInPermissionRule | null>(null)
  const [permBusy, setPermBusy] = useState(false)
  const [permFormError, setPermFormError] = useState<string | null>(null)
  const [permFormStatus, setPermFormStatus] = useState<string | null>(null)
  const [permListError, setPermListError] = useState<string | null>(null)
  const [ruleKind, setRuleKind] = useState<PermissionRuleKind>('command')
  const [rulePattern, setRulePattern] = useState('')
  const [ruleDecision, setRuleDecision] = useState<PermissionRuleDecision>('allow')

  const loadApprovals = useCallback(() => {
    listProjectApprovalModes(projectId)
      .then((res) => {
        if (res && Array.isArray(res.providers)) {
          setApprovals(res)
        }
      })
      .catch(() => {
        // Ignore when endpoint is unavailable in isolated unit tests.
      })
  }, [projectId])

  const loadMcpCatalog = useCallback(() => {
    fetchMcpToolCatalog(projectId)
      .then((catalog) => {
        if (catalog.kanbanshift.length > 0 || catalog.jira.length > 0 || catalog.project.length > 0) {
          setMcpCatalog(catalog)
        } else {
          setMcpCatalog(null)
        }
      })
      .catch(() => {
        // Ignore when endpoint is unavailable in isolated unit tests.
      })
  }, [projectId])

  const loadAutomation = useCallback(
    () =>
      fetchAutomation(projectId)
        .then((next) => {
          setAutomation(next)
          setMcpListError(null)
        })
        .catch((e: unknown) => setMcpListError(apiErrorMessage(e, 'Could not load project MCP tools.'))),
    [projectId],
  )

  const loadPermissions = useCallback(
    () =>
      listPermissionRules(projectId)
        .then((next) => {
          setPermissions(normalizePermissionRules(next))
          setPermListError(null)
        })
        .catch((e: unknown) => setPermListError(apiErrorMessage(e, 'Could not load the permission rules.'))),
    [projectId],
  )

  useEffect(() => {
    loadApprovals()
  }, [loadApprovals, externalRefreshKey])

  useEffect(() => {
    loadMcpCatalog()
  }, [loadMcpCatalog, externalRefreshKey])

  useEffect(() => {
    void loadAutomation()
  }, [loadAutomation, externalRefreshKey])

  useEffect(() => {
    void loadPermissions()
  }, [loadPermissions, externalRefreshKey])

  useRealtimeEvents(realtime, APPROVAL_EVENTS, projectId, loadApprovals)
  useRealtimeEvents(realtime, PROVIDER_EVENTS, null, loadApprovals)

  const activeApprovals = approvals?.projectId === projectId ? approvals : null

  const commitApproval = async (kind: ProviderKind, nextMode: ApprovalMode, confirmFullAccess: boolean) => {
    setSavingApproval(kind)
    setApprovalError(null)

    try {
      const updated = await setProjectApprovalMode(projectId, kind, nextMode, confirmFullAccess)
      setApprovals(updated)
    } catch (e) {
      setApprovalError(apiErrorMessage(e, 'Could not update the default approval level.'))
    } finally {
      setSavingApproval(null)
    }
  }

  const handleSelectApproval = (kind: ProviderKind, nextMode: ApprovalMode) => {
    if (nextMode === 'fullAccess' && !activeApprovals?.fullAccessConfirmed) {
      setPendingFullAccess(kind)
      return
    }

    void commitApproval(kind, nextMode, false)
  }

  const mcpTools = useMemo(() => (automation?.rules ?? []).filter((entry) => entry.rule.kind === 'mcp'), [automation])

  const resetMcpDraft = () => {
    setMcpDraft(createInitialRule('mcp'))
    setEditingMcp(false)
  }

  const submitMcp = async (event: FormEvent) => {
    event.preventDefault()

    if (!mcpDraft.name.trim() || !mcpDraft.body.trim()) {
      return
    }

    setMcpBusy(true)
    setMcpFormError(null)
    setMcpFormStatus(null)
    setMcpListError(null)

    try {
      await saveAutomationRule(projectId, {
        ...createInitialRule('mcp'),
        name: mcpDraft.name.trim(),
        body: mcpDraft.body.trim(),
        global: false,
      })
      resetMcpDraft()
      setAutomation(await fetchAutomation(projectId))
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
      setMcpFormStatus('Saved MCP read tool for review (disabled until trusted).')
    } catch (e) {
      setMcpFormError(apiErrorMessage(e, 'Could not save the MCP read tool.'))
    } finally {
      setMcpBusy(false)
    }
  }

  const runMcpAction = async (entry: AutomationEntry, action: 'trust' | 'disable' | 'delete') => {
    if (action === 'delete' && !window.confirm(`Delete ${entry.rule.name}?`)) {
      return
    }

    setMcpBusy(true)
    setMcpFormError(null)
    setMcpFormStatus(null)
    setMcpListError(null)

    try {
      await actAutomationRule(projectId, entry, action)
      setAutomation(await fetchAutomation(projectId))
      loadMcpCatalog()
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
    } catch (e) {
      setMcpListError(apiErrorMessage(e, 'Could not update the MCP read tool.'))
    } finally {
      setMcpBusy(false)
    }
  }

  const commitBuiltInRule = async (rule: BuiltInPermissionRule, nextEnabled: boolean, confirmDisableDenial: boolean) => {
    setSavingBuiltInId(rule.id)
    setPermListError(null)
    setPermFormStatus(null)

    try {
      const updated = await setBuiltInPermissionRule(projectId, rule.id, nextEnabled, confirmDisableDenial)
      setPermissions(normalizePermissionRules(updated))
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
      setPermFormStatus(nextEnabled ? `Enabled built-in rule: ${rule.title}.` : `Disabled built-in rule: ${rule.title}.`)
    } catch (e) {
      setPermListError(apiErrorMessage(e, 'Could not update the built-in permission rule.'))
    } finally {
      setSavingBuiltInId(null)
    }
  }

  const handleToggleBuiltInRule = (rule: BuiltInPermissionRule) => {
    if (savingBuiltInId !== null) {
      return
    }

    if (rule.tier === 'deny' && rule.enabled) {
      setPendingDisableRule(rule)
      return
    }

    void commitBuiltInRule(rule, !rule.enabled, false)
  }

  const removeRule = async (ruleId: string) => {
    setPermBusy(true)
    setPermFormError(null)
    setPermFormStatus(null)
    setPermListError(null)

    try {
      await removePermissionRule(projectId, ruleId)
      const fresh = await listPermissionRules(projectId)
      setPermissions(normalizePermissionRules(fresh))
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
    } catch (e) {
      setPermListError(apiErrorMessage(e, 'Could not remove the permission rule.'))
    } finally {
      setPermBusy(false)
    }
  }

  const submitPermissionRule = async (event: FormEvent) => {
    event.preventDefault()

    if (!rulePattern.trim()) {
      return
    }

    setPermBusy(true)
    setPermFormError(null)
    setPermFormStatus(null)
    setPermListError(null)

    try {
      await addPermissionRule(projectId, { kind: ruleKind, pattern: rulePattern.trim(), decision: ruleDecision })
      setRulePattern('')
      const fresh = await listPermissionRules(projectId)
      setPermissions(normalizePermissionRules(fresh))
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
      setPermFormStatus('Added permission rule.')
    } catch (e) {
      setPermFormError(apiErrorMessage(e, 'Could not add the permission rule.'))
    } finally {
      setPermBusy(false)
    }
  }

  const jsonValue = useMemo<ToolsPermissionsJson>(
    () => ({
      rules: (permissions?.rules ?? [])
        .filter((rule) => !rule.ticketId)
        .map((rule) => ({
          decision: rule.decision,
          kind: rule.kind,
          pattern: rule.pattern,
        })),
      mcpTools: mcpTools.map((entry) => serializeMcpTool(entry.rule)),
    }),
    [permissions, mcpTools],
  )

  const applyJson = async (parsed: unknown) => {
    const payload = parsed as ToolsPermissionsJson

    const desiredRuleMap = new Map<string, PermissionJsonRule>()

    for (const item of payload.rules) {
      const normalized: PermissionJsonRule = {
        decision: item.decision,
        kind: item.kind,
        pattern: item.pattern.trim(),
      }
      desiredRuleMap.set(permissionRuleKey(normalized), normalized)
    }

    const currentProjectRules = (permissions?.rules ?? []).filter((rule) => !rule.ticketId)
    const existingRuleKeys = new Set<string>()
    const rulesToRemove = []

    for (const existing of currentProjectRules) {
      const key = permissionRuleKey(existing)

      if (desiredRuleMap.has(key)) {
        existingRuleKeys.add(key)
      } else {
        rulesToRemove.push(existing)
      }
    }

    const rulesToAdd = [...desiredRuleMap.entries()].filter(([key]) => !existingRuleKeys.has(key)).map(([, rule]) => rule)
    const desiredMcpRules = payload.mcpTools.map(mcpToolFromJson)

    setPermBusy(true)
    setMcpBusy(true)
    setPermFormError(null)
    setPermFormStatus(null)
    setPermListError(null)
    setMcpFormError(null)
    setMcpFormStatus(null)
    setMcpListError(null)

    try {
      for (const existing of rulesToRemove) {
        await removePermissionRule(projectId, existing.id)
      }

      for (const rule of rulesToAdd) {
        await addPermissionRule(projectId, rule)
      }

      await applyScopedAutomationRules(projectId, 'mcp', automation?.rules ?? [], desiredMcpRules)

      const [freshPermissions, freshAutomation] = await Promise.all([listPermissionRules(projectId), fetchAutomation(projectId)])
      setPermissions(normalizePermissionRules(freshPermissions))
      setAutomation(freshAutomation)
      setSuggestionsRefreshKey((value) => value + 1)
      setSyncToken((value) => value + 1)
    } catch (e) {
      await Promise.all([
        listPermissionRules(projectId)
          .then((r) => setPermissions(normalizePermissionRules(r)))
          .catch(() => undefined),
        fetchAutomation(projectId)
          .then(setAutomation)
          .catch(() => undefined),
      ])
      setSuggestionsRefreshKey((value) => value + 1)
      throw e
    } finally {
      setPermBusy(false)
      setMcpBusy(false)
    }
  }

  const refreshAll = () => {
    loadApprovals()
    loadMcpCatalog()
    void loadAutomation()
    void loadPermissions()
    setSuggestionsRefreshKey((value) => value + 1)
    setSyncToken((value) => value + 1)
  }

  const handleSuggestionTrusted = useCallback(async () => {
    await Promise.all([loadAutomation(), loadPermissions()])
    loadMcpCatalog()
    setSuggestionsRefreshKey((value) => value + 1)
    setSyncToken((value) => value + 1)
  }, [loadAutomation, loadMcpCatalog, loadPermissions])

  return (
    <>
      <ProjectSettingsSplit
        editor={
          <ProjectJsonEditor
            title="Tools & permissions JSON"
            description="Edit custom project permission rules and read-only MCP tools directly."
            hint="Built-in D15 rules are always enforced. New or updated MCP tools stay disabled until you review and trust them."
            value={jsonValue}
            busy={permBusy || mcpBusy}
            syncToken={syncToken + externalRefreshKey}
            schemaDef="permissionsManifest"
            validateWithSchema={validateToolsPermissionsEditorWithSchema}
            validate={validateToolsPermissionsJson}
            onApply={applyJson}
          />
        }
      >
        <Card as="section" aria-label="Tools & permissions" padding="none">
          <CardHeader>
            <div className="flex flex-col gap-0.5">
              <CardTitle serif>Tools &amp; permissions</CardTitle>
              <p className="text-[13px] text-muted-foreground">
                Configure per-project approval defaults, project MCP read tools, and custom command or tool rules.
              </p>
            </div>
            <Button variant="secondary" disabled={permBusy || mcpBusy} onClick={refreshAll}>
              <RefreshCw aria-hidden="true" className="size-4" />
              Refresh
            </Button>
          </CardHeader>

          <div className="@container flex flex-col gap-6 p-4">
            <RepositorySuggestionsSection
              projectId={projectId}
              categories={TOOLS_SUGGESTION_CATEGORIES}
              refreshKey={suggestionsRefreshKey + externalRefreshKey}
              onTrusted={handleSuggestionTrusted}
            />

            {/* 1. Per-project approval defaults (moved from Settings -> Providers) */}
            <section aria-label="Approval defaults" className="flex flex-col gap-3">
              <div className="flex flex-col gap-0.5">
                <h3 className="text-[15px] font-semibold text-foreground">Default approval levels</h3>
                <p className="text-[13px] text-muted-foreground">
                  Choose the starting approval level for each provider in {projectName}. Always-denied Git and credential guardrails stay active at every level.
                </p>
              </div>

              <ul aria-label="Provider approval defaults" className="flex flex-col gap-2.5">
                {PROVIDER_OPTIONS.map(({ value: kind, label }) => {
                  const supportedModes = supportedApprovalModesFor(kind, activeApprovals)
                  const currentApproval = defaultApprovalModeFor(kind, activeApprovals, supportedModes)
                  const approvalMeta = APPROVAL_MODES[currentApproval] ?? APPROVAL_MODES.ask
                  const ApprovalIcon = approvalMeta.icon
                  const isReadOnlyOnly = supportedModes.length === 1 && supportedModes[0] === 'readOnly'

                  return (
                    <li key={kind} className="flex flex-col gap-1.5 rounded-card border border-border bg-surface p-3.5">
                      <div className="flex flex-wrap items-center justify-between gap-2.5">
                        <span className="inline-flex items-center gap-2 text-[14px] font-semibold text-foreground">
                          <Bot aria-hidden="true" className="size-4 text-muted-foreground" />
                          <span>{label}</span>
                        </span>
                        <div className="flex items-center gap-2">
                          <ApprovalIcon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
                          <select
                            aria-label={`Default approval level for ${label}`}
                            value={currentApproval}
                            disabled={savingApproval === kind || isReadOnlyOnly}
                            onChange={(e) => handleSelectApproval(kind, e.target.value as ApprovalMode)}
                            className={`${FIELD_INPUT_CLASS} w-52 max-w-full`}
                          >
                            {supportedModes.map((mode) => (
                              <option key={mode} value={mode}>
                                {APPROVAL_MODES[mode].label}
                              </option>
                            ))}
                          </select>
                        </div>
                      </div>
                      <p className="text-[13px] text-muted-foreground">{approvalMeta.help}</p>
                    </li>
                  )
                })}
              </ul>

              <FormFeedback error={approvalError} />
            </section>

            {/* 2. Project MCP read tools */}
            <section aria-label="Project MCP read tools" className="flex flex-col gap-3 border-t border-border pt-5">
              <div className="flex flex-col gap-0.5">
                <h3 className="text-[15px] font-semibold text-foreground">Project MCP read tools</h3>
                <p className="text-[13px] text-muted-foreground">
                  Register project-scoped read-only MCP tools exposed through the KanbanShift proxy. Each tool requires review before agents can call it.
                </p>
              </div>

              <form onSubmit={(e) => void submitMcp(e)} aria-label="MCP read tool form" className="flex flex-col gap-3 rounded-card border border-border bg-surface p-3.5">
                <Field id="settings-mcp-name" label="Exact tool name">
                  <input
                    value={mcpDraft.name}
                    placeholder="get_build_status"
                    disabled={mcpBusy}
                    onChange={(e) => setMcpDraft((prev) => ({ ...prev, name: e.target.value }))}
                    className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`}
                  />
                </Field>

                <Field
                  id="settings-mcp-body"
                  label="Description / configuration"
                  hint="Use an HTTPS or loopback URL without credentials; only explicitly read-only tools are accepted."
                >
                  <textarea
                    rows={2}
                    disabled={mcpBusy}
                    placeholder="https://127.0.0.1:8080/mcp"
                    value={mcpDraft.body}
                    onChange={(e) => setMcpDraft((prev) => ({ ...prev, body: e.target.value }))}
                    className="w-full rounded-input border border-input bg-card p-3 font-mono text-[12.5px] text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50"
                  />
                </Field>

                <div className="flex flex-wrap items-center gap-2">
                  <Button type="submit" variant="primary" disabled={mcpBusy || !mcpDraft.name.trim() || !mcpDraft.body.trim()}>
                    Save for review
                  </Button>
                  {editingMcp && (
                    <Button variant="secondary" disabled={mcpBusy} onClick={resetMcpDraft}>
                      Cancel
                    </Button>
                  )}
                </div>

                <FormFeedback error={mcpFormError} status={mcpFormStatus} />
              </form>

              <FormFeedback error={mcpListError} />

              {automation && mcpTools.length === 0 && <p className="text-[14px] text-muted-foreground">No project MCP read tools configured yet.</p>}

              {mcpTools.length > 0 && (
                <div aria-label="Configured MCP read tools" className="flex flex-col gap-2.5">
                  {mcpTools.map((entry) => (
                    <AgentItemRow
                      key={`${entry.id}-${entry.version}`}
                      entry={entry}
                      overridesGlobalName={null}
                      busy={mcpBusy}
                      onTrust={() => void runMcpAction(entry, 'trust')}
                      onDisable={() => void runMcpAction(entry, 'disable')}
                      onEdit={() => {
                        setMcpDraft({ ...entry.rule })
                        setEditingMcp(true)
                        setMcpFormError(null)
                        setMcpFormStatus(null)
                      }}
                      onDelete={() => void runMcpAction(entry, 'delete')}
                    />
                  ))}
                </div>
              )}

              {mcpCatalog && (
                <section aria-label="Available MCP tools catalog" className="mt-2 flex flex-col gap-3 rounded-card border border-border bg-card p-3.5">
                  <div className="flex flex-col gap-0.5">
                    <h4 className="flex items-center gap-1.5 text-[14px] font-semibold text-foreground">
                      <Wrench aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
                      <span>Available MCP tools</span>
                    </h4>
                    <p className="text-[13px] text-muted-foreground">
                      Click any tool to read a plain-English explanation of what data it reads, its parameters, scope, and when agents use it.
                    </p>
                  </div>
                  <McpToolCatalogGroups mcpTools={mcpCatalog} />
                </section>
              )}
            </section>

            {/* 3. Permission rules (D15) */}
            <section aria-label="Permission rules" className="flex flex-col gap-3 border-t border-border pt-5">
              <div className="flex flex-col gap-0.5">
                <h3 className="text-[15px] font-semibold text-foreground">Permission rules</h3>
                <p className="text-[13px] text-muted-foreground">
                  Control built-in D15 guardrails and custom command or tool rules for structured agent runs in {projectName}. Interactive terminals follow D33.
                </p>
              </div>

              {permissions && permissions.builtIn.rules && permissions.builtIn.rules.length > 0 ? (
                <div className="flex flex-col gap-3">
                  <BuiltInRulesPanel
                    title="Built-in denials"
                    ariaLabel="Always denied"
                    tier="deny"
                    rules={permissions.builtIn.rules.filter((rule) => rule.tier === 'deny')}
                    savingId={savingBuiltInId}
                    onToggle={handleToggleBuiltInRule}
                  />
                  <BuiltInRulesPanel
                    title="Allowed without asking"
                    ariaLabel="Allowed without asking"
                    tier="allow"
                    rules={permissions.builtIn.rules.filter((rule) => rule.tier === 'allow')}
                    savingId={savingBuiltInId}
                    onToggle={handleToggleBuiltInRule}
                  />
                </div>
              ) : (
                permissions && (
                  <div className="grid gap-3 @[480px]:grid-cols-2">
                    <section aria-label="Always denied" className="min-w-0 break-words rounded-card border border-border bg-surface p-3">
                      <h4 className="flex items-center gap-1.5 text-[13px] font-semibold text-danger">
                        <ShieldX aria-hidden="true" className="size-4 shrink-0" />
                        <span>Always denied</span>
                      </h4>
                      <ul className="mt-1.5 ml-5 list-disc text-[13px] text-muted-foreground">
                        {permissions.builtIn.alwaysDenied.map((item) => (
                          <li key={item}>{item}</li>
                        ))}
                      </ul>
                    </section>
                    <section aria-label="Allowed without asking" className="min-w-0 break-words rounded-card border border-border bg-surface p-3">
                      <h4 className="flex items-center gap-1.5 text-[13px] font-semibold text-success">
                        <ShieldCheck aria-hidden="true" className="size-4 shrink-0" />
                        <span>Allowed without asking</span>
                      </h4>
                      <ul className="mt-1.5 ml-5 list-disc text-[13px] text-muted-foreground">
                        {permissions.builtIn.alwaysAllowed.map((item) => (
                          <li key={item}>{item}</li>
                        ))}
                      </ul>
                    </section>
                  </div>
                )
              )}

              <p className="text-[13px] text-muted-foreground">
                Enabled built-in denials always win, then custom deny rules, then allow rules; anything else asks you in structured runs.
              </p>

              <FormFeedback error={permListError} />

              {permissions && permissions.rules.length === 0 && <p className="text-[14px] text-muted-foreground">No custom rules yet.</p>}
              {permissions && permissions.rules.length > 0 && (
                <ul aria-label="Custom permission rules" className="flex flex-col gap-2">
                  {permissions.rules.map((rule) => (
                    <li key={rule.id} className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[13px]">
                      {rule.decision === 'allow' ? (
                        <Chip tone="success" icon={ShieldCheck}>
                          Allow
                        </Chip>
                      ) : (
                        <Chip tone="danger" icon={ShieldX}>
                          Deny
                        </Chip>
                      )}
                      <span className="text-muted-foreground">{rule.kind === 'command' ? 'command' : 'tool'}</span>
                      <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-foreground" title={rule.pattern}>
                        {rule.pattern}
                      </span>
                      <span className="text-[12px] text-muted-foreground">{rule.ticketId ? 'this ticket only' : 'project'}</span>
                      <Button
                        variant="icon"
                        disabled={permBusy}
                        onClick={() => void removeRule(rule.id)}
                        aria-label={`Remove rule ${rule.pattern}`}
                        title="Remove"
                        className="hover:text-danger"
                      >
                        <Trash2 aria-hidden="true" className="size-4" />
                      </Button>
                    </li>
                  ))}
                </ul>
              )}

              <form onSubmit={(e) => void submitPermissionRule(e)} aria-label="Add permission rule" className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3.5">
                <div className="flex flex-wrap items-end gap-2.5">
                  <Field id="settings-rule-decision" label="Decision" className="w-28">
                    <select
                      value={ruleDecision}
                      disabled={permBusy}
                      onChange={(e) => setRuleDecision(e.target.value as PermissionRuleDecision)}
                      className={FIELD_INPUT_CLASS}
                    >
                      <option value="allow">Allow</option>
                      <option value="deny">Deny</option>
                    </select>
                  </Field>
                  <Field id="settings-rule-kind" label="Kind" className="w-32">
                    <select
                      value={ruleKind}
                      disabled={permBusy}
                      onChange={(e) => setRuleKind(e.target.value as PermissionRuleKind)}
                      className={FIELD_INPUT_CLASS}
                    >
                      <option value="command">Command</option>
                      <option value="tool">Tool</option>
                    </select>
                  </Field>
                  <Field id="settings-rule-pattern" label="Pattern" className="min-w-0 basis-48 flex-1">
                    <input
                      value={rulePattern}
                      disabled={permBusy}
                      onChange={(e) => setRulePattern(e.target.value)}
                      placeholder={ruleKind === 'command' ? 'npm install *' : 'WebFetch'}
                      aria-describedby="settings-rule-pattern-hint"
                      className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`}
                    />
                  </Field>
                  <Button type="submit" variant="primary" disabled={permBusy || !rulePattern.trim()}>
                    <Plus aria-hidden="true" className="size-4" />
                    Add rule
                  </Button>
                </div>
                <p id="settings-rule-pattern-hint" className="text-[13px] text-muted-foreground">
                  A trailing * matches any command starting with the prefix.
                </p>
                <FormFeedback error={permFormError} status={permFormStatus} />
              </form>
            </section>
          </div>
        </Card>
      </ProjectSettingsSplit>

      <FullAccessConfirmDialog
        open={pendingFullAccess !== null}
        projectName={projectName}
        busy={savingApproval !== null}
        onCancel={() => setPendingFullAccess(null)}
        onConfirm={() => {
          if (!pendingFullAccess) {
            return
          }

          const target = pendingFullAccess
          setPendingFullAccess(null)
          void commitApproval(target, 'fullAccess', true)
        }}
      />

      <DisableBuiltInRuleDialog
        rule={pendingDisableRule}
        projectName={projectName}
        busy={savingBuiltInId !== null}
        onCancel={() => setPendingDisableRule(null)}
        onConfirm={() => {
          if (!pendingDisableRule) {
            return
          }

          const target = pendingDisableRule
          setPendingDisableRule(null)
          void commitBuiltInRule(target, false, true)
        }}
      />
    </>
  )
}

function BuiltInRulesPanel({
  title,
  ariaLabel,
  tier,
  rules,
  savingId,
  onToggle,
}: {
  title: string
  ariaLabel: string
  tier: 'deny' | 'allow'
  rules: BuiltInPermissionRule[]
  savingId: string | null
  onToggle: (rule: BuiltInPermissionRule) => void
}) {
  const isDeny = tier === 'deny'
  const HeadingIcon = isDeny ? ShieldX : ShieldCheck

  return (
    <section aria-label={ariaLabel} className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3.5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className={`flex items-center gap-1.5 text-[13px] font-semibold ${isDeny ? 'text-danger' : 'text-success'}`}>
          <HeadingIcon aria-hidden="true" className="size-4 shrink-0" />
          <span>{title}</span>
        </h4>
        <span className="font-mono text-[12px] text-muted-foreground">
          {rules.filter((r) => r.enabled).length}/{rules.length} on
        </span>
      </div>
      <ul className="flex flex-col gap-2">
        {rules.map((rule) => {
          const busy = savingId === rule.id
          return (
            <li
              key={rule.id}
              className="flex flex-wrap items-start justify-between gap-3 rounded-card border border-border bg-card px-3 py-2.5"
            >
              <div className="flex min-w-0 flex-1 flex-col gap-0.5">
                <div className="flex flex-wrap items-center gap-2">
                  <span className="text-[13.5px] font-medium text-foreground">{rule.title}</span>
                  {rule.enabled ? (
                    <Chip tone={isDeny ? 'danger' : 'success'} icon={isDeny ? ShieldX : ShieldCheck}>
                      On
                    </Chip>
                  ) : (
                    <Chip tone={isDeny ? 'warning' : 'neutral'} icon={isDeny ? ShieldOff : CircleOff}>
                      Off
                    </Chip>
                  )}
                </div>
                <span className="text-[12.5px] text-muted-foreground">{rule.description}</span>
              </div>

              <button
                type="button"
                role="switch"
                aria-checked={rule.enabled}
                aria-label={rule.title}
                disabled={savingId !== null}
                onClick={() => onToggle(rule)}
                className={`inline-flex h-8 shrink-0 cursor-pointer items-center gap-1.5 rounded-pill border px-3 text-[12.5px] font-medium transition-colors duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50 ${
                  rule.enabled
                    ? 'border-primary bg-primary text-primary-foreground'
                    : 'border-input bg-surface text-foreground hover:bg-muted'
                }`}
              >
                <span>{busy ? 'Saving…' : rule.enabled ? 'On' : 'Off'}</span>
              </button>
            </li>
          )
        })}
      </ul>
    </section>
  )
}
