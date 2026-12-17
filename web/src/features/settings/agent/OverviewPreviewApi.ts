import {
  AGENT_WORKFLOW_STEP_OPTIONS,
  PROVIDER_OPTIONS,
  formatProviderScope,
  formatStepScope,
  type AgentWorkflowStepKey,
  type WorkflowStepKey,
} from '../../../lib/agentLabels'
import { api } from '../../../lib/api'
import type { ApprovalMode } from '../../../lib/approvals'
import type { PermissionRule } from '../../../lib/permissions'
import type { ProviderKind } from '../../../lib/providers'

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
  }
  projectRules: PermissionRule[]
}

export interface AgentMcpToolDescriptor {
  name: string
  description: string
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

function asMcpToolList(value: unknown): AgentMcpToolDescriptor[] {
  if (!Array.isArray(value)) {
    return []
  }

  return value
    .filter((item): item is Record<string, unknown> => isRecord(item) && typeof item.name === 'string')
    .map((item) => ({
      name: item.name as string,
      description: typeof item.description === 'string' ? item.description : '',
    }))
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
