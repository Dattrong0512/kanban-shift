import {
  AGENT_WORKFLOW_STEP_OPTIONS,
  PROVIDER_OPTIONS,
  formatProviderScope,
  formatStepScope,
  type AgentWorkflowStepKey,
  type WorkflowStepKey,
} from '../../../lib/agentLabels'
import { api } from '../../../lib/api'
import type { ApprovalMode } from '../../agents/approvals'
import type { BuiltInPermissionRule, PermissionRule } from '../../workflow/permissionsApi'
import type { ProviderKind } from '../../providers/providerApi'

export type WorkflowStepId = WorkflowStepKey

export interface WorkflowStepOption {
  value: AgentWorkflowStepKey
  label: string
}

export interface ProviderOption {
  value: ProviderKind
  label: string
}

export const PREVIEW_WORKFLOW_STEPS: readonly WorkflowStepOption[] = AGENT_WORKFLOW_STEP_OPTIONS

export const PREVIEW_PROVIDERS: readonly ProviderOption[] = PROVIDER_OPTIONS

export interface AgentConfigPreviewSkillEntry {
  id: string
  name: string
  version: number
  scope: string
  description: string
  line: string
  overridesGlobal: boolean
  step?: string
  steps?: string[]
  provider?: string
  providers?: string[]
  sourceHash?: string | null
  repoRoot?: boolean
}

export interface AgentConfigPreviewSkills {
  entries: AgentConfigPreviewSkillEntry[]
  usedChars: number
  budgetChars: number
  omittedCount: number
  totalMatchingCount: number
}

export interface AgentConfigPreviewHook {
  id: string
  name: string
  event: string
  step: string
  steps?: string[]
  blocking: boolean
  scope: string
  trusted: boolean
  enabled: boolean
  active: boolean
  overridesGlobal: boolean
  sourceHash?: string | null
  repoRoot?: boolean
}

export interface AgentConfigPreviewPermissions {
  projectDefaultApprovalMode: ApprovalMode
  effectiveApprovalMode: ApprovalMode
  readOnlyStep: boolean
  builtIn: {
    alwaysDenied: string[]
    alwaysAllowed: string[]
    rules?: BuiltInPermissionRule[]
  }
  projectRules: PermissionRule[]
}

export interface AgentMcpToolParameter {
  name: string
  type: string
  required: boolean
  description: string
}

export interface AgentMcpToolDescriptor {
  name: string
  description: string
  readsData?: string | null
  scope?: string | null
  whenUsed?: string | null
  parameters?: AgentMcpToolParameter[]
  source?: string | null
  available?: boolean
  availabilityNote?: string | null
}

export interface AgentConfigPreviewMcpTools {
  jiraConnected: boolean
  kanbanshift: AgentMcpToolDescriptor[]
  jira: AgentMcpToolDescriptor[]
  project: AgentMcpToolDescriptor[]
}

export interface AgentConfigPreviewMemory {
  verifiedCount: number
  wouldInject: boolean
}

export interface AgentConfigPreview {
  projectId: string
  step: WorkflowStepId
  provider: ProviderKind
  skills: AgentConfigPreviewSkills
  hooks: AgentConfigPreviewHook[]
  permissions: AgentConfigPreviewPermissions
  mcpTools: AgentConfigPreviewMcpTools
  memory: AgentConfigPreviewMemory
}

const VALID_APPROVAL_MODES = new Set<ApprovalMode>(['ask', 'autoEdits', 'fullAccess', 'readOnly'])

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function asApprovalMode(value: unknown, fallback: ApprovalMode): ApprovalMode {
  if (typeof value === 'string' && VALID_APPROVAL_MODES.has(value as ApprovalMode)) {
    return value as ApprovalMode
  }

  return fallback
}

function asFiniteNumber(value: unknown, fallback: number): number {
  if (typeof value === 'number' && Number.isFinite(value)) {
    return value
  }

  return fallback
}

function asStringArray(value: unknown): string[] {
  if (!Array.isArray(value)) {
    return []
  }

  return value.filter((item): item is string => typeof item === 'string')
}

function asMcpToolParameters(value: unknown): AgentMcpToolParameter[] {
  if (!Array.isArray(value)) {
    return []
  }

  return value
    .filter((item): item is Record<string, unknown> => isRecord(item) && typeof item.name === 'string')
    .map((item) => ({
      name: item.name as string,
      type: typeof item.type === 'string' ? item.type : 'string',
      required: Boolean(item.required),
      description: typeof item.description === 'string' ? item.description : '',
    }))
}

function asMcpToolList(value: unknown): AgentMcpToolDescriptor[] {
  if (!Array.isArray(value)) {
    return []
  }

  return value
    .filter((item): item is Record<string, unknown> => isRecord(item) && typeof item.name === 'string')
    .map((item) => ({
      name: item.name as string,
      description: typeof item.description === 'string' ? item.description : '',
      readsData: typeof item.readsData === 'string' ? item.readsData : null,
      scope: typeof item.scope === 'string' ? item.scope : null,
      whenUsed: typeof item.whenUsed === 'string' ? item.whenUsed : null,
      parameters: Array.isArray(item.parameters) ? asMcpToolParameters(item.parameters) : [],
      source: typeof item.source === 'string' ? item.source : null,
      available: typeof item.available === 'boolean' ? item.available : true,
      availabilityNote: typeof item.availabilityNote === 'string' ? item.availabilityNote : null,
    }))
}

function asBuiltInRules(value: unknown): BuiltInPermissionRule[] {
  if (!Array.isArray(value)) {
    return []
  }

  return value
    .filter((item): item is Record<string, unknown> => isRecord(item) && typeof item.id === 'string' && typeof item.title === 'string')
    .map((item) => ({
      id: item.id as string,
      tier: item.tier === 'allow' ? 'allow' : 'deny',
      title: item.title as string,
      description: typeof item.description === 'string' ? item.description : '',
      riskWarning: typeof item.riskWarning === 'string' ? item.riskWarning : null,
      enabled: typeof item.enabled === 'boolean' ? item.enabled : true,
    }))
}

export function normalizeMcpToolCatalog(raw: unknown): AgentConfigPreviewMcpTools {
  const root = isRecord(raw) ? raw : {}
  return {
    jiraConnected: Boolean(root.jiraConnected),
    kanbanshift: asMcpToolList(root.kanbanshift),
    jira: asMcpToolList(root.jira),
    project: asMcpToolList(root.project),
  }
}

export async function fetchMcpToolCatalog(projectId: string, signal?: AbortSignal): Promise<AgentConfigPreviewMcpTools> {
  const raw = await api<unknown>(`/api/projects/${encodeURIComponent(projectId)}/mcp-tools`, { signal })
  return normalizeMcpToolCatalog(raw)
}

export function normalizeAgentConfigPreview(
  raw: unknown,
  fallbackProjectId: string,
  fallbackStep: WorkflowStepId,
  fallbackProvider: ProviderKind,
): AgentConfigPreview {
  const root = isRecord(raw) ? raw : {}
  const rawSkills = isRecord(root.skills) ? root.skills : {}
  const rawPermissions = isRecord(root.permissions) ? root.permissions : {}
  const rawBuiltIn = isRecord(rawPermissions.builtIn) ? rawPermissions.builtIn : {}
  const rawMcp = isRecord(root.mcpTools) ? root.mcpTools : {}
  const rawMemory = isRecord(root.memory) ? root.memory : {}

  const entries: AgentConfigPreviewSkillEntry[] = Array.isArray(rawSkills.entries)
    ? rawSkills.entries
        .filter((item): item is Record<string, unknown> => isRecord(item) && typeof item.name === 'string')
        .map((item, index) => ({
          id: typeof item.id === 'string' ? item.id : `skill-${index}`,
          name: item.name as string,
          version: asFiniteNumber(item.version, 1),
          scope: typeof item.scope === 'string' ? item.scope : 'project',
          description: typeof item.description === 'string' ? item.description : '',
          line: typeof item.line === 'string' ? item.line : '',
          overridesGlobal: Boolean(item.overridesGlobal),
          step: typeof item.step === 'string' ? item.step : undefined,
          steps: Array.isArray(item.steps) ? asStringArray(item.steps) : undefined,
          provider: typeof item.provider === 'string' ? item.provider : undefined,
          providers: Array.isArray(item.providers) ? asStringArray(item.providers) : undefined,
          sourceHash: typeof item.sourceHash === 'string' ? item.sourceHash : null,
          repoRoot: typeof item.repoRoot === 'boolean' ? item.repoRoot : undefined,
        }))
    : []

  const hooks: AgentConfigPreviewHook[] = Array.isArray(root.hooks)
    ? root.hooks
        .filter((item): item is Record<string, unknown> => isRecord(item) && typeof item.name === 'string')
        .map((item, index) => ({
          id: typeof item.id === 'string' ? item.id : `hook-${index}`,
          name: item.name as string,
          event: typeof item.event === 'string' ? item.event : '',
          step: typeof item.step === 'string' ? item.step : '*',
          steps: Array.isArray(item.steps) ? asStringArray(item.steps) : undefined,
          blocking: Boolean(item.blocking),
          scope: typeof item.scope === 'string' ? item.scope : 'project',
          trusted: Boolean(item.trusted),
          enabled: Boolean(item.enabled),
          active: Boolean(item.active),
          overridesGlobal: Boolean(item.overridesGlobal),
          sourceHash: typeof item.sourceHash === 'string' ? item.sourceHash : null,
          repoRoot: typeof item.repoRoot === 'boolean' ? item.repoRoot : undefined,
        }))
    : []

  const projectRules: PermissionRule[] = Array.isArray(rawPermissions.projectRules)
    ? (rawPermissions.projectRules as PermissionRule[])
    : []

  return {
    projectId: typeof root.projectId === 'string' ? root.projectId : fallbackProjectId,
    step: typeof root.step === 'string' ? (root.step as WorkflowStepId) : fallbackStep,
    provider: typeof root.provider === 'string' ? (root.provider as ProviderKind) : fallbackProvider,
    skills: {
      entries,
      usedChars: asFiniteNumber(rawSkills.usedChars, 0),
      budgetChars: asFiniteNumber(rawSkills.budgetChars, 1500),
      omittedCount: asFiniteNumber(rawSkills.omittedCount, 0),
      totalMatchingCount: asFiniteNumber(rawSkills.totalMatchingCount, entries.length),
    },
    hooks,
    permissions: {
      projectDefaultApprovalMode: asApprovalMode(rawPermissions.projectDefaultApprovalMode, 'ask'),
      effectiveApprovalMode: asApprovalMode(rawPermissions.effectiveApprovalMode, 'readOnly'),
      readOnlyStep: Boolean(rawPermissions.readOnlyStep),
      builtIn: {
        alwaysDenied: asStringArray(rawBuiltIn.alwaysDenied),
        alwaysAllowed: asStringArray(rawBuiltIn.alwaysAllowed),
        rules: Array.isArray(rawBuiltIn.rules) ? asBuiltInRules(rawBuiltIn.rules) : undefined,
      },
      projectRules,
    },
    mcpTools: {
      jiraConnected: Boolean(rawMcp.jiraConnected),
      kanbanshift: asMcpToolList(rawMcp.kanbanshift),
      jira: asMcpToolList(rawMcp.jira),
      project: asMcpToolList(rawMcp.project),
    },
    memory: {
      verifiedCount: asFiniteNumber(rawMemory.verifiedCount, 0),
      wouldInject: Boolean(rawMemory.wouldInject),
    },
  }
}

export function agentConfigPreviewUrl(projectId: string, step: WorkflowStepId, provider: ProviderKind): string {
  return `/api/projects/${encodeURIComponent(projectId)}/agent-config/preview?step=${encodeURIComponent(step)}&provider=${encodeURIComponent(provider)}`
}

export async function fetchAgentConfigPreview(
  projectId: string,
  step: WorkflowStepId,
  provider: ProviderKind,
  signal?: AbortSignal,
): Promise<AgentConfigPreview> {
  const raw = await api<AgentConfigPreview>(agentConfigPreviewUrl(projectId, step, provider), { signal })
  return normalizeAgentConfigPreview(raw, projectId, step, provider)
}

export function formatWorkflowStepLabel(step: string, steps?: readonly string[]): string {
  return formatStepScope(steps, step)
}

export function formatProviderLabel(provider: ProviderKind | string, providers?: readonly string[]): string {
  return formatProviderScope(providers, provider)
}
