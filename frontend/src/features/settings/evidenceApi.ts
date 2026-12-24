import { api } from '../../lib/api'

/** One run folder below the evidence folder. Entries without `kind` belong to no known run. */
export interface EvidenceEntry {
  key: string
  files: number
  sizeBytes: number
  kind?: 'test' | 'qa' | null
  ticketId?: string | null
  issueKey?: string | null
  title?: string | null
  projectId?: string | null
  projectName?: string | null
  runNumber?: number | null
  result?: string | null
  startedAt?: number | null
  running: boolean
  links: number
}

export interface EvidenceSettingsValues {
  warnBytes: number
  keepRuns?: number | null
}

export interface EvidenceOverview {
  totalBytes: number
  totalFiles: number
  entries: EvidenceEntry[]
  settings: EvidenceSettingsValues
  problem?: string | null
}

export interface DeleteEvidenceResult {
  deletedFiles: number
  deletedBytes: number
  failures: { key: string; files: number; reason: string }[]
}

export interface RetentionPreview {
  runs: number
  files: number
  sizeBytes: number
}

export function getEvidence(signal?: AbortSignal): Promise<EvidenceOverview> {
  return api('/api/evidence', { signal })
}

/** `files` and `sizeBytes` are what the user confirmed. The server deletes nothing when they no longer match. */
export function deleteEvidence(body: { keys: string[]; files: number; sizeBytes: number }): Promise<DeleteEvidenceResult> {
  return api('/api/evidence/delete', { method: 'POST', body })
}

export function previewRetention(keepRuns: number): Promise<RetentionPreview> {
  return api(`/api/evidence/retention-preview?keepRuns=${keepRuns}`)
}

export function saveEvidenceSettings(
  body: EvidenceSettingsValues & { files?: number; sizeBytes?: number },
): Promise<EvidenceSettingsValues> {
  return api('/api/evidence/settings', { method: 'PUT', body })
}

const UNITS = ['B', 'KB', 'MB', 'GB', 'TB'] as const

export const GIGABYTE = 1024 ** 3

/** 1.24 GB, 63 MB, 512 B. */
export function formatBytes(bytes: number): string {
  let value = Math.max(0, bytes)
  let unit = 0

  while (value >= 1024 && unit < UNITS.length - 1) {
    value /= 1024
    unit += 1
  }

  const digits = unit === 0 || value >= 100 ? 0 : value >= 10 ? 1 : 2
  return `${Number(value.toFixed(digits))} ${UNITS[unit]}`
}

export function countOf(count: number, noun: string): string {
  return `${count.toLocaleString('en')} ${noun}${count === 1 ? '' : 's'}`
}
