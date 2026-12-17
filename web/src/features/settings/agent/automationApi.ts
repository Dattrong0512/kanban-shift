import {
  AGENT_WORKFLOW_STEP_OPTIONS,
  PROVIDER_OPTIONS,
  PROVIDER_SCOPE_OPTIONS,
  WORKFLOW_STEP_OPTIONS,
  formatProviderScope,
  formatStepScope,
} from '../../../lib/agentLabels'
import { api } from '../../../lib/api'

export { AGENT_WORKFLOW_STEP_OPTIONS, PROVIDER_OPTIONS, PROVIDER_SCOPE_OPTIONS, WORKFLOW_STEP_OPTIONS, formatProviderScope, formatStepScope }

export type AutomationKind = 'skill' | 'hook' | 'mcp'

export interface AutomationRule {
  sourceHash: string | null
  kind: AutomationKind
  name: string
  body: string
  description?: string | null
  event: string
  step: string
  steps?: string[]
  provider: string
  providers?: string[]
  order: number
  timeout: number
  blocking: boolean
  global: boolean
  repoRoot: boolean
}

export interface AutomationEntry {
  id: string
  version: number
  hash: string
  enabled: boolean
  trusted: boolean
  rule: AutomationRule
}

export interface HookRunEntry {
  name: string
  event: string
  status: string
  output: string
  at: number
}

export interface AutomationOverview {
  events: string[]
  suggestions: AutomationRule[]
  rules: AutomationEntry[]
  runs: HookRunEntry[]
}

export interface GlobalProjectOption {
  id: string
  name: string
}

export interface GlobalRuleProjectRef {
  projectId: string
  projectName: string
}

export interface GlobalRuleEntry extends AutomationEntry {
  usedBy: GlobalRuleProjectRef[]
  overriddenBy: GlobalRuleProjectRef[]
}

export interface GlobalAgentConfigResponse {
  projects: GlobalProjectOption[]
  events: string[]
  skills: GlobalRuleEntry[]
  hooks: GlobalRuleEntry[]
}

export interface CopiedRuleItem {
  projectId: string
  ruleId: string
  kind: AutomationKind
  name: string
  version: number
  hash: string
  enabled: boolean
  trusted: boolean
}

export interface CopyRuleResponse {
  copied: CopiedRuleItem[]
}

export interface SkillJsonItem {
  name: string
  description?: string
  body: string
  step?: string
  provider?: string
  global?: boolean
}

export interface SkillsJson {
  skills: SkillJsonItem[]
}

export interface HookJsonItem {
  name: string
  body: string
  event?: string
  step?: string
  order?: number
  timeout?: number
  blocking?: boolean
  global?: boolean
  repoRoot?: boolean
}

export interface HooksJson {
  hooks: HookJsonItem[]
}

export interface McpToolJsonItem {
  name: string
  description?: string
  body: string
}

export type ManifestSuggestionCategory = 'skills' | 'hooks' | 'mcp' | 'verification' | 'permissions'
export type ManifestSuggestionStatus = 'new' | 'changed' | 'matching'

export interface ManifestSuggestionItem {
  category: ManifestSuggestionCategory
  name: string
  sourcePath: string
  sourceHash: string
  content: unknown
  currentContent: unknown
  status: ManifestSuggestionStatus
  validationError: string | null
}

export interface RepositorySuggestionsResponse {
  projectId: string
  manifestRoot: string
  skills: ManifestSuggestionItem[]
  hooks: ManifestSuggestionItem[]
  mcp: ManifestSuggestionItem[]
  verification: ManifestSuggestionItem[]
  permissions: ManifestSuggestionItem[]
}

export interface TrustSuggestionRequest {
  category: ManifestSuggestionCategory
  name: string
  sourceHash: string
}

export interface TrustSuggestionResponse {
  category: ManifestSuggestionCategory
  name: string
  sourcePath: string
  sourceHash: string
  trusted: boolean
}

export type ExportFileStatus = 'create' | 'unchanged' | 'changed'

export interface ExportFileDiff {
  path: string
  status: ExportFileStatus
  currentContent: string | null
  proposedContent: string
}

export interface ExportAgentConfigRequest {
  overwrite?: boolean
  dryRun?: boolean
}

export interface ExportAgentConfigResponse {
  written: string[]
  conflicts: string[]
  files: ExportFileDiff[]
}

export const WORKFLOW_STEPS = WORKFLOW_STEP_OPTIONS.map((item) => item.value)

export const SKILL_PROVIDERS = PROVIDER_SCOPE_OPTIONS

export const DEFAULT_HOOK_EVENTS = [
  'BeforeTicketStart',
  'BeforeWorkflowStart',
  'AfterWorkflowComplete',
  'BeforeStepStart',
  'AfterStepComplete',
  'BeforeAgentStart',
  'AfterAgentResponse',
  'OnPlanRejected',
  'OnCodeRejected',
  'OnReworkRequested',
  'BeforeTesting',
  'AfterTesting',
  'OnError',
  'OnSessionCancelled',
] as const

export function createInitialRule(kind: AutomationKind): AutomationRule {
  return {
    sourceHash: null,
    kind,
    name: '',
    body: '',
    event: 'BeforeStepStart',
    step: '*',
    steps: ['*'],
    provider: '*',
    providers: ['*'],
    order: 10,
    timeout: 60,
    blocking: false,
    global: false,
    repoRoot: false,
  }
}

export function automationBasePath(projectId: string): string {
  return `/api/projects/${encodeURIComponent(projectId)}/automation`
}

export function normalizeAutomationOverview(raw: unknown): AutomationOverview {
  if (!isPlainObject(raw)) {
    return { events: [], suggestions: [], rules: [], runs: [] }
  }

  return {
    events: Array.isArray(raw.events) ? (raw.events as string[]) : [],
    suggestions: Array.isArray(raw.suggestions) ? (raw.suggestions as AutomationRule[]) : [],
    rules: Array.isArray(raw.rules) ? (raw.rules as AutomationEntry[]) : [],
    runs: Array.isArray(raw.runs) ? (raw.runs as HookRunEntry[]) : [],
  }
}

export async function fetchAutomation(projectId: string): Promise<AutomationOverview> {
  const data = await api<unknown>(automationBasePath(projectId))
  return normalizeAutomationOverview(data)
}

export async function saveAutomationRule(projectId: string, rule: AutomationRule): Promise<void> {
  await api(automationBasePath(projectId), { method: 'PUT', body: rule })
}

export async function actAutomationRule(projectId: string, entry: AutomationEntry, action: 'trust' | 'disable' | 'delete'): Promise<void> {
  await api(`${automationBasePath(projectId)}/${encodeURIComponent(entry.id)}`, {
    method: 'POST',
    body: { action, hash: entry.hash, version: entry.version },
  })
}

export function normalizeGlobalAgentConfig(raw: unknown): GlobalAgentConfigResponse {
  if (!isPlainObject(raw)) {
    return { projects: [], events: [], skills: [], hooks: [] }
  }

  const projects: GlobalProjectOption[] = Array.isArray(raw.projects)
    ? raw.projects
        .filter((item): item is Record<string, unknown> => isPlainObject(item) && typeof item.id === 'string' && typeof item.name === 'string')
        .map((item) => ({ id: item.id as string, name: item.name as string }))
    : []

  const normalizeGlobalEntries = (value: unknown): GlobalRuleEntry[] => {
    if (!Array.isArray(value)) {
      return []
    }

    return value.map((item) => {
      const entry = item as Partial<GlobalRuleEntry>
      return {
        ...(entry as AutomationEntry),
        usedBy: Array.isArray(entry.usedBy) ? entry.usedBy : [],
        overriddenBy: Array.isArray(entry.overriddenBy) ? entry.overriddenBy : [],
      }
    })
  }

  return {
    projects,
    events: Array.isArray(raw.events) ? (raw.events as string[]) : [],
    skills: normalizeGlobalEntries(raw.skills),
    hooks: normalizeGlobalEntries(raw.hooks),
  }
}

export async function fetchGlobalAgentConfig(signal?: AbortSignal): Promise<GlobalAgentConfigResponse> {
  const data = await api<unknown>('/api/agent-config/global', { signal })
  return normalizeGlobalAgentConfig(data)
}

export async function saveGlobalRule(rule: AutomationRule): Promise<GlobalRuleEntry> {
  const data = await api<GlobalRuleEntry>('/api/agent-config/global', {
    method: 'PUT',
    body: {
      ...rule,
      global: true,
      sourceHash: null,
    },
  })
  return {
    ...data,
    usedBy: Array.isArray(data?.usedBy) ? data.usedBy : [],
    overriddenBy: Array.isArray(data?.overriddenBy) ? data.overriddenBy : [],
  }
}

export async function actGlobalRule(
  entry: Pick<AutomationEntry, 'id' | 'version' | 'hash'>,
  action: 'trust' | 'disable' | 'delete',
): Promise<GlobalAgentConfigResponse> {
  const data = await api<unknown>(`/api/agent-config/global/${encodeURIComponent(entry.id)}`, {
    method: 'POST',
    body: { action, version: entry.version, hash: entry.hash },
  })
  return normalizeGlobalAgentConfig(data)
}

export async function copyAgentRule(ruleId: string, targetProjectIds: readonly string[]): Promise<CopyRuleResponse> {
  const data = await api<unknown>(`/api/agent-config/${encodeURIComponent(ruleId)}/copy`, {
    method: 'POST',
    body: { targetProjectIds },
  })

  if (!isPlainObject(data) || !Array.isArray(data.copied)) {
    return { copied: [] }
  }

  return { copied: data.copied as CopiedRuleItem[] }
}

export async function promoteAgentRule(ruleId: string): Promise<GlobalRuleEntry> {
  const data = await api<GlobalRuleEntry>(`/api/agent-config/${encodeURIComponent(ruleId)}/promote`, {
    method: 'POST',
  })
  return {
    ...data,
    usedBy: Array.isArray(data?.usedBy) ? data.usedBy : [],
    overriddenBy: Array.isArray(data?.overriddenBy) ? data.overriddenBy : [],
  }
}

export function agentConfigBasePath(projectId: string): string {
  return `/api/projects/${encodeURIComponent(projectId)}/agent-config`
}

export function normalizeRepositorySuggestions(raw: unknown): RepositorySuggestionsResponse {
  if (!isPlainObject(raw)) {
    return {
      projectId: '',
      manifestRoot: '.kanbanshift',
      skills: [],
      hooks: [],
      mcp: [],
      verification: [],
      permissions: [],
    }
  }

  return {
    projectId: typeof raw.projectId === 'string' ? raw.projectId : '',
    manifestRoot: typeof raw.manifestRoot === 'string' ? raw.manifestRoot : '.kanbanshift',
    skills: Array.isArray(raw.skills) ? (raw.skills as ManifestSuggestionItem[]) : [],
    hooks: Array.isArray(raw.hooks) ? (raw.hooks as ManifestSuggestionItem[]) : [],
    mcp: Array.isArray(raw.mcp) ? (raw.mcp as ManifestSuggestionItem[]) : [],
    verification: Array.isArray(raw.verification) ? (raw.verification as ManifestSuggestionItem[]) : [],
    permissions: Array.isArray(raw.permissions) ? (raw.permissions as ManifestSuggestionItem[]) : [],
  }
}

export async function fetchRepositorySuggestions(projectId: string, signal?: AbortSignal): Promise<RepositorySuggestionsResponse> {
  const data = await api<unknown>(`${agentConfigBasePath(projectId)}/suggestions`, { signal })
  return normalizeRepositorySuggestions(data)
}

export async function trustRepositorySuggestion(projectId: string, request: TrustSuggestionRequest): Promise<TrustSuggestionResponse> {
  return api<TrustSuggestionResponse>(`${agentConfigBasePath(projectId)}/suggestions/trust`, {
    method: 'POST',
    body: request,
  })
}

export function normalizeExportResponse(raw: unknown): ExportAgentConfigResponse {
  if (!isPlainObject(raw)) {
    return { written: [], conflicts: [], files: [] }
  }

  return {
    written: Array.isArray(raw.written) ? (raw.written as string[]) : [],
    conflicts: Array.isArray(raw.conflicts) ? (raw.conflicts as string[]) : [],
    files: Array.isArray(raw.files) ? (raw.files as ExportFileDiff[]) : [],
  }
}

export async function exportAgentConfig(
  projectId: string,
  request: ExportAgentConfigRequest,
  signal?: AbortSignal,
): Promise<ExportAgentConfigResponse> {
  const data = await api<unknown>(`${agentConfigBasePath(projectId)}/export`, {
    method: 'POST',
    body: request,
    signal,
  })
  return normalizeExportResponse(data)
}

export function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

export function automationRuleKey(kind: AutomationKind, name: string, global: boolean): string {
  const owner = kind === 'mcp' ? 'project' : global ? '*' : 'project'
  return `${kind}\0${owner}\0${name.trim().toLowerCase()}`
}

export function findGlobalOverrideName(entry: AutomationEntry, allEntries: readonly AutomationEntry[]): string | null {
  if (entry.rule.global) {
    return null
  }

  const targetName = entry.rule.name.trim().toLowerCase()
  const match = allEntries.find(
    (other) =>
      other.id !== entry.id &&
      other.rule.kind === entry.rule.kind &&
      other.rule.global &&
      other.rule.name.trim().toLowerCase() === targetName,
  )

  return match ? match.rule.name : null
}

export function formatSkillProvider(provider: string, providers?: readonly string[]): string {
  return formatProviderScope(providers, provider)
}

export function formatWorkflowStep(step: string, steps?: readonly string[]): string {
  return formatStepScope(steps, step)
}

export function serializeSkill(rule: AutomationRule): SkillJsonItem {
  const hasValidDescription =
    typeof rule.description === 'string' && rule.description.trim().length > 0 && rule.description.trim().length <= 160

  return {
    name: rule.name,
    ...(hasValidDescription ? { description: rule.description!.trim() } : {}),
    body: rule.body,
    step: rule.step,
    provider: rule.provider,
  }
}

export function serializeHook(rule: AutomationRule): HookJsonItem {
  return {
    name: rule.name,
    body: rule.body,
    event: rule.event,
    step: rule.step,
    order: rule.order,
    timeout: rule.timeout,
    blocking: rule.blocking,
    repoRoot: rule.repoRoot,
  }
}

export function serializeMcpTool(rule: AutomationRule): McpToolJsonItem {
  const hasValidDescription =
    typeof rule.description === 'string' && rule.description.trim().length > 0 && rule.description.trim().length <= 200

  return {
    name: rule.name,
    ...(hasValidDescription ? { description: rule.description!.trim() } : {}),
    body: rule.body,
  }
}

export function skillFromJson(item: SkillJsonItem): AutomationRule {
  const step = item.step ?? '*'
  const provider = item.provider ?? '*'

  return {
    ...createInitialRule('skill'),
    name: item.name.trim(),
    ...(typeof item.description === 'string' && item.description.trim().length > 0 ? { description: item.description.trim() } : {}),
    body: item.body,
    step,
    steps: step.split(',').map((s) => s.trim()).filter(Boolean),
    provider,
    providers: provider.split(',').map((p) => p.trim()).filter(Boolean),
    global: item.global ?? false,
  }
}

export function hookFromJson(item: HookJsonItem): AutomationRule {
  const step = item.step ?? '*'

  return {
    ...createInitialRule('hook'),
    name: item.name.trim(),
    body: item.body,
    event: item.event ?? 'BeforeStepStart',
    step,
    steps: step.split(',').map((s) => s.trim()).filter(Boolean),
    order: item.order ?? 10,
    timeout: item.timeout ?? 60,
    blocking: item.blocking ?? false,
    global: item.global ?? false,
    repoRoot: item.repoRoot ?? false,
  }
}

export function mcpToolFromJson(item: McpToolJsonItem): AutomationRule {
  return {
    ...createInitialRule('mcp'),
    name: item.name.trim(),
    ...(typeof item.description === 'string' && item.description.trim().length > 0 ? { description: item.description.trim() } : {}),
    body: item.body,
    global: false,
  }
}

export function sameAutomationRule(existing: AutomationRule, next: AutomationRule): boolean {
  if (existing.kind !== next.kind || existing.name !== next.name || existing.body !== next.body) {
    return false
  }

  if (next.kind === 'mcp') {
    if (next.description !== undefined && (existing.description ?? null) !== next.description) {
      return false
    }

    return true
  }

  if (existing.global !== next.global || existing.step !== next.step) {
    return false
  }

  if (next.kind === 'skill') {
    if (next.description !== undefined && (existing.description ?? null) !== next.description) {
      return false
    }

    return existing.provider === next.provider
  }

  return (
    existing.event === next.event &&
    existing.order === next.order &&
    existing.timeout === next.timeout &&
    existing.blocking === next.blocking &&
    existing.repoRoot === next.repoRoot
  )
}

export function validateSkillsJson(parsed: unknown): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with a "skills" array.'
  }

  if (!Array.isArray(parsed.skills)) {
    return '"skills" must be an array.'
  }

  const seen = new Set<string>()

  for (let i = 0; i < parsed.skills.length; i += 1) {
    const item = parsed.skills[i]

    if (!isPlainObject(item)) {
      return `skills[${i}] must be an object.`
    }

    if (typeof item.name !== 'string' || item.name.trim().length === 0) {
      return `skills[${i}].name must be a non-empty string.`
    }

    if (item.description !== undefined && (typeof item.description !== 'string' || item.description.trim().length === 0)) {
      return `skills[${i}].description must be a non-empty string when provided.`
    }

    if (typeof item.body !== 'string' || item.body.trim().length === 0) {
      return `skills[${i}].body must be a non-empty string.`
    }

    if (item.step !== undefined && typeof item.step !== 'string') {
      return `skills[${i}].step must be a string.`
    }

    if (item.provider !== undefined && typeof item.provider !== 'string') {
      return `skills[${i}].provider must be a string.`
    }

    if (item.global !== undefined && typeof item.global !== 'boolean') {
      return `skills[${i}].global must be a boolean.`
    }

    const key = automationRuleKey('skill', item.name, Boolean(item.global))

    if (seen.has(key)) {
      return `Duplicate skill entry at skills[${i}].`
    }

    seen.add(key)
  }

  return null
}

export function validateHooksJson(parsed: unknown): string | null {
  if (!isPlainObject(parsed)) {
    return 'Root value must be a JSON object with a "hooks" array.'
  }

  if (!Array.isArray(parsed.hooks)) {
    return '"hooks" must be an array.'
  }

  const seen = new Set<string>()

  for (let i = 0; i < parsed.hooks.length; i += 1) {
    const item = parsed.hooks[i]

    if (!isPlainObject(item)) {
      return `hooks[${i}] must be an object.`
    }

    if (typeof item.name !== 'string' || item.name.trim().length === 0) {
      return `hooks[${i}].name must be a non-empty string.`
    }

    if (typeof item.body !== 'string' || item.body.trim().length === 0) {
      return `hooks[${i}].body must be a non-empty string.`
    }

    if (item.event !== undefined && typeof item.event !== 'string') {
      return `hooks[${i}].event must be a string.`
    }

    if (item.step !== undefined && typeof item.step !== 'string') {
      return `hooks[${i}].step must be a string.`
    }

    if (item.order !== undefined) {
      if (typeof item.order !== 'number' || !Number.isFinite(item.order) || item.order < 0 || item.order > 999) {
        return `hooks[${i}].order must be a number between 0 and 999.`
      }
    }

    if (item.timeout !== undefined) {
      if (typeof item.timeout !== 'number' || !Number.isFinite(item.timeout) || item.timeout < 1 || item.timeout > 300) {
        return `hooks[${i}].timeout must be a number between 1 and 300.`
      }
    }

    if (item.blocking !== undefined && typeof item.blocking !== 'boolean') {
      return `hooks[${i}].blocking must be a boolean.`
    }

    const eventName = typeof item.event === 'string' ? item.event : 'BeforeStepStart'

    if (item.blocking === true && !eventName.startsWith('Before')) {
      return `hooks[${i}].blocking can only be true on Before* events.`
    }

    if (item.global !== undefined && typeof item.global !== 'boolean') {
      return `hooks[${i}].global must be a boolean.`
    }

    if (item.repoRoot !== undefined && typeof item.repoRoot !== 'boolean') {
      return `hooks[${i}].repoRoot must be a boolean.`
    }

    const key = automationRuleKey('hook', item.name, Boolean(item.global))

    if (seen.has(key)) {
      return `Duplicate hook entry at hooks[${i}].`
    }

    seen.add(key)
  }

  return null
}

export function validateMcpToolsList(items: unknown, fieldName = 'mcpTools'): string | null {
  if (!Array.isArray(items)) {
    return `"${fieldName}" must be an array.`
  }

  const seen = new Set<string>()

  for (let i = 0; i < items.length; i += 1) {
    const item = items[i]

    if (!isPlainObject(item)) {
      return `${fieldName}[${i}] must be an object.`
    }

    if (typeof item.name !== 'string' || item.name.trim().length === 0) {
      return `${fieldName}[${i}].name must be a non-empty string.`
    }

    if (item.description !== undefined && (typeof item.description !== 'string' || item.description.length > 200)) {
      return `${fieldName}[${i}].description must be a string up to 200 characters.`
    }

    if (typeof item.body !== 'string' || item.body.trim().length === 0) {
      return `${fieldName}[${i}].body must be a non-empty string.`
    }

    const key = automationRuleKey('mcp', item.name, false)

    if (seen.has(key)) {
      return `Duplicate MCP tool entry at ${fieldName}[${i}].`
    }

    seen.add(key)
  }

  return null
}

/**
 * Applies a diff for ONE automation kind (`skill`, `hook`, or `mcp`), preserving all other kinds untouched
 * and never auto-trusting new or modified definitions (D25).
 */
export async function applyScopedAutomationRules(
  projectId: string,
  kind: AutomationKind,
  currentEntries: readonly AutomationEntry[],
  desiredRules: readonly AutomationRule[],
): Promise<void> {
  const scopedCurrent = currentEntries.filter((entry) => entry.rule.kind === kind)
  const desiredByKey = new Map(desiredRules.map((rule) => [automationRuleKey(rule.kind, rule.name, rule.global), rule]))
  const existingByKey = new Map(scopedCurrent.map((entry) => [automationRuleKey(entry.rule.kind, entry.rule.name, entry.rule.global), entry]))

  const toDelete = scopedCurrent.filter((entry) => !desiredByKey.has(automationRuleKey(entry.rule.kind, entry.rule.name, entry.rule.global)))
  const toSave = desiredRules.filter((rule) => {
    const existing = existingByKey.get(automationRuleKey(rule.kind, rule.name, rule.global))

    if (!existing) {
      return true
    }

    return !sameAutomationRule(existing.rule, rule)
  })

  for (const entry of toDelete) {
    await actAutomationRule(projectId, entry, 'delete')
  }

  for (const rule of toSave) {
    await saveAutomationRule(projectId, rule)
  }
}
