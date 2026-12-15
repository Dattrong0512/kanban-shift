import { api } from './api'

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

export interface PermissionRules {
  rules: PermissionRule[]
  builtIn: { alwaysDenied: string[]; alwaysAllowed: string[] }
}

const base = (projectId: string) => `/api/projects/${encodeURIComponent(projectId)}/permission-rules`

export const listPermissionRules = (projectId: string) => api<PermissionRules>(base(projectId))

export const addPermissionRule = (projectId: string, rule: { kind: PermissionRuleKind; pattern: string; decision: PermissionRuleDecision }) =>
  api<PermissionRule>(base(projectId), { method: 'POST', body: rule })

export const removePermissionRule = (projectId: string, ruleId: string) =>
  api<void>(`${base(projectId)}/${encodeURIComponent(ruleId)}`, { method: 'DELETE' })
