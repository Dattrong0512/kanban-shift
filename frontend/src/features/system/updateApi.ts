import { api } from '../../lib/api'

export type AppUpdateState =
  | 'idle'
  | 'checking'
  | 'upToDate'
  | 'available'
  | 'downloading'
  | 'verifying'
  | 'restarting'
  | 'error'

export interface AppUpdateStatus {
  state: AppUpdateState
  currentVersion: string
  latestVersion: string | null
  updateAvailable: boolean
  canApply: boolean
  releaseUrl: string | null
  downloadedBytes: number
  totalBytes: number | null
  progressPercent: number | null
  checkedAt: number | null
  error: string | null
}

export function isAppUpdateStatus(value: unknown): value is AppUpdateStatus {
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    return false
  }

  const candidate = value as Record<string, unknown>

  return (
    typeof candidate.state === 'string' &&
    typeof candidate.currentVersion === 'string' &&
    typeof candidate.updateAvailable === 'boolean' &&
    typeof candidate.canApply === 'boolean'
  )
}

export function getAppUpdateStatus(refresh = false, signal?: AbortSignal): Promise<AppUpdateStatus> {
  return api<AppUpdateStatus>(refresh ? '/api/system/update?refresh=1' : '/api/system/update', signal ? { signal } : {})
}

export function applyAppUpdate(): Promise<AppUpdateStatus> {
  return api<AppUpdateStatus>('/api/system/update/apply', { method: 'POST' })
}
