import { api } from '../../lib/api'
import type { ApprovalMode } from '../agents/approvals'

export type ProviderKind = 'claudeCode' | 'codex' | 'geminiCli'
export type AdditionalProviderKind = 'geminiCli'
export type AuthState = 'unknown' | 'loggedOut' | 'loggedIn' | 'expired'
export type ProfileAuthMode = 'subscription' | 'apiKey'

export interface ProviderModel {
  older?: boolean
  resolvedId?: string | null
  id: string
  displayName: string
  isDefault: boolean
  /** Reasoning effort levels the CLI accepts for this model (empty or missing = no choice). */
  efforts?: string[] | null
  defaultEffort?: string | null
  /** Optional CLI-reported model description shown as tooltip. */
  description?: string | null
}

export interface ProviderProfile {
  id: string
  provider: ProviderKind
  name: string
  authMode: ProfileAuthMode
  hasKey: boolean
  defaultModel: string | null
  isDefault: boolean
}

interface QuotaWindow {
  name: string
  usedPercent: number
  resetsAt: number | null
  limited: boolean
}

export interface ProviderQuota {
  windows: QuotaWindow[]
  limited: boolean
  resetsAt: number | null
  usingOverage: boolean
  plan: string | null
  updatedAt: number
}

export interface ProviderStatus {
  kind: ProviderKind
  displayName: string
  installed: boolean
  executablePath: string | null
  pathOverridden: boolean
  version: string | null
  verifiedVersion: string
  versionVerified: boolean
  auth: {
    state: AuthState
    method: string | null
    plan: string | null
    account: string | null
    detail: string | null
    checkedAt: number | null
  }
  models: ProviderModel[]
  profiles: ProviderProfile[]
  loginCommand: string
  installHint: string
  sandboxStatus: string | null
  detectedAt: number | null
  /** D5: subscription quota as last reported by the CLI (null until a session reported it). */
  quota?: ProviderQuota | null
  /** Which CLI update brings the newest models; null when the installed CLI has them. */
  modelNotice?: string | null
  supportedApprovalModes?: ApprovalMode[]
}

interface AdditionalCapabilities {
  streaming: boolean
  resume: boolean
  liveSteering: 'none' | 'queued' | 'inject'
  interrupt: boolean
  readOnly: boolean
  approvalRequests: boolean
  strictMcp: boolean
  nativeStructuredOutput: boolean
}

export interface AdditionalCliReadiness {
  kind: AdditionalProviderKind
  name: string
  installed: boolean
  version: string | null
  verifiedVersion: string
  versionVerified: boolean
  jsonEvents: boolean
  planMode: boolean
  readyForAsk: boolean
  allowedModes: string[]
  blockedReason: string | null
  writeBlockedReason: string | null
  capabilities: AdditionalCapabilities
  executablePath?: string | null
  pathOverridden?: boolean
  supportedApprovalModes?: ApprovalMode[]
  models?: ProviderModel[]
  modelsUnavailableReason?: string | null
}

export const listProviders = () => api<ProviderStatus[]>('/api/providers')

export function isProviderChecking(provider: ProviderStatus): boolean {
  return provider.detectedAt === null
}

export function isProviderReady(provider: ProviderStatus): boolean {
  return provider.installed && (provider.auth.state === 'loggedIn' || provider.profiles.some((f) => f.isDefault && f.authMode === 'apiKey'))
}

export const refreshProvider = (kind: ProviderKind) => api<ProviderStatus>(`/api/providers/${kind}/refresh`, { method: 'POST' })

export interface ProviderTestResult {
  ok: boolean
  model: string | null
  durationMs: number
  detail: string
  signInRefused: boolean
}

/** Sends one short message with the provider's own CLI. */
export const testProvider = (kind: ProviderKind) => api<ProviderTestResult>(`/api/providers/${kind}/test`, { method: 'POST' })

export const setProviderPath = (kind: ProviderKind, path: string) =>
  api<ProviderStatus>(`/api/providers/${kind}/path`, { method: 'PUT', body: { path } })

export const openProviderLogin = (kind: ProviderKind) => api<{ opened: boolean }>(`/api/providers/${kind}/login`, { method: 'POST' })

/** Opens a console with `claude setup-token`. */
export const openLongLivedLogin = () => api<{ opened: boolean }>('/api/providers/claudeCode/long-lived/open', { method: 'POST' })

export const saveLongLivedLogin = (token: string) =>
  api<ProviderStatus>('/api/providers/claudeCode/long-lived', { method: 'PUT', body: { token } })

export const removeLongLivedLogin = () => api<ProviderStatus>('/api/providers/claudeCode/long-lived', { method: 'DELETE' })

export const addProfile = (kind: ProviderKind, body: { name: string; authMode: ProfileAuthMode; apiKey?: string; defaultModel?: string }) =>
  api<ProviderProfile>(`/api/providers/${kind}/profiles`, { method: 'POST', body })

export const updateProfile = (id: string, body: { defaultModel?: string; isDefault?: boolean }) =>
  api<ProviderProfile>(`/api/provider-profiles/${id}`, { method: 'PUT', body })

export const deleteProfile = (id: string) => api<void>(`/api/provider-profiles/${id}`, { method: 'DELETE' })

export const listAdditionalProviders = () => api<AdditionalCliReadiness[]>('/api/providers/additional')

export const checkAdditionalProviders = () => api<AdditionalCliReadiness[]>('/api/providers/check-additional', { method: 'POST' })

export const setAdditionalProviderPath = (kind: AdditionalProviderKind, path: string) =>
  api<AdditionalCliReadiness>(`/api/providers/additional/${kind}/path`, { method: 'PUT', body: { path } })
