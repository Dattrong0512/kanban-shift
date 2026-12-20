import { api } from '../../lib/api'

export type PermissionRuleKind = 'command' | 'tool'
export type PermissionRuleDecision = 'allow' | 'deny'

/** A user rule of the D15 policy; `ticketId` null = the whole project. */
export interface PermissionRule {
  id: string
  projectId: string
  ticketId: string | null
  kind: PermissionRuleKind
  pattern: string
  decision: PermissionRuleDecision
  source: 'settings' | 'approval'
  createdAt: number
}

/** One per-project switchable built-in D15 rule used in structured runs (all ON by default). */
export interface BuiltInPermissionRule {
  id: string
  tier: 'deny' | 'allow'
  title: string
  description: string
  riskWarning: string | null
  enabled: boolean
}

export interface PermissionRules {
  rules: PermissionRule[]
  builtIn: {
    alwaysDenied: string[]
    alwaysAllowed: string[]
    rules?: BuiltInPermissionRule[]
  }
}

const base = (projectId: string) => `/api/projects/${encodeURIComponent(projectId)}/permission-rules`

export const listPermissionRules = (projectId: string) => api<PermissionRules>(base(projectId))

export const setBuiltInPermissionRule = (
  projectId: string,
  ruleId: string,
  enabled: boolean,
  confirmDisableDenial = false,
) =>
  api<PermissionRules>(`${base(projectId)}/built-in/${encodeURIComponent(ruleId)}`, {
    method: 'PUT',
    body: { enabled, confirmDisableDenial },
  })

export const addPermissionRule = (projectId: string, rule: { kind: PermissionRuleKind; pattern: string; decision: PermissionRuleDecision }) =>
  api<PermissionRule>(base(projectId), { method: 'POST', body: rule })

export const removePermissionRule = (projectId: string, ruleId: string) =>
  api<void>(`${base(projectId)}/${encodeURIComponent(ruleId)}`, { method: 'DELETE' })
