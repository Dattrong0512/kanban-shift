import { api } from './api'

export type ProviderKind = 'claudeCode' | 'codex'
export type AuthState = 'unknown' | 'loggedOut' | 'loggedIn' | 'expired'
export type ProfileAuthMode = 'subscription' | 'apiKey'

export interface ProviderModel {
  id: string
  displayName: string
  isDefault: boolean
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

export interface QuotaWindow {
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
}

export const listProviders = () => api<ProviderStatus[]>('/api/providers')

export const refreshProvider = (kind: ProviderKind) => api<ProviderStatus>(`/api/providers/${kind}/refresh`, { method: 'POST' })

export const setProviderPath = (kind: ProviderKind, path: string) =>
  api<ProviderStatus>(`/api/providers/${kind}/path`, { method: 'PUT', body: { path } })

export const openProviderLogin = (kind: ProviderKind) => api<{ opened: boolean }>(`/api/providers/${kind}/login`, { method: 'POST' })

export const addProfile = (kind: ProviderKind, body: { name: string; authMode: ProfileAuthMode; apiKey?: string; defaultModel?: string }) =>
  api<ProviderProfile>(`/api/providers/${kind}/profiles`, { method: 'POST', body })

export const updateProfile = (id: string, body: { defaultModel?: string; isDefault?: boolean }) =>
  api<ProviderProfile>(`/api/provider-profiles/${id}`, { method: 'PUT', body })

export const deleteProfile = (id: string) => api<void>(`/api/provider-profiles/${id}`, { method: 'DELETE' })
