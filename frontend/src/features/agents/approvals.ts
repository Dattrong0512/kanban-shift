import { AlertTriangle, FileCheck2, Lock, ShieldAlert, type LucideIcon } from 'lucide-react'
import type { ChipTone } from '../../shared/ui/Chip'
import { api } from '../../lib/api'
import type { ProviderKind } from '../providers/providerApi'

export type ApprovalMode = 'ask' | 'autoEdits' | 'fullAccess' | 'readOnly'

export interface ApprovalModeMeta {
  id: ApprovalMode
  label: string
  help: string
  icon: LucideIcon
  tone: ChipTone
}

export const APPROVAL_MODES: Record<ApprovalMode, ApprovalModeMeta> = {
  ask: {
    id: 'ask',
    label: 'Ask every time',
    help: 'Ask before editing files or running unapproved commands.',
    icon: ShieldAlert,
    tone: 'neutral',
  },
  autoEdits: {
    id: 'autoEdits',
    label: 'Auto-approve edits',
    help: 'Approve file edits in the ticket workspace; commands still ask.',
    icon: FileCheck2,
    tone: 'running',
  },
  fullAccess: {
    id: 'fullAccess',
    label: 'Full access',
    help: 'Run workspace edits and commands without prompts; Git guardrails stay active.',
    icon: AlertTriangle,
    tone: 'warning',
  },
  readOnly: {
    id: 'readOnly',
    label: 'Read only',
    help: 'Inspect and search files only; edits and shell commands stay blocked.',
    icon: Lock,
    tone: 'neutral',
  },
}

interface ProviderApprovalDefault {
  provider: ProviderKind
  approvalMode: ApprovalMode
  supportedModes: ApprovalMode[]
  updatedAt: number | null
}

export interface ProjectApprovalModes {
  projectId: string
  fullAccessConfirmed: boolean
  fullAccessConfirmedAt: number | null
  providers: ProviderApprovalDefault[]
}

const WRITE_MODES: readonly ApprovalMode[] = ['ask', 'autoEdits', 'fullAccess']
const READ_ONLY_MODES: readonly ApprovalMode[] = ['readOnly']

export function supportedApprovalModesFor(
  provider: ProviderKind | '' | null,
  saved?: ProjectApprovalModes | null,
  fallbackModes?: readonly ApprovalMode[] | null,
): readonly ApprovalMode[] {
  if (!provider) {
    return READ_ONLY_MODES
  }

  const providers = Array.isArray(saved?.providers) ? saved.providers : []
  const row = providers.find((p) => p.provider === provider)

  if (row && Array.isArray(row.supportedModes) && row.supportedModes.length > 0) {
    return row.supportedModes
  }

  if (fallbackModes && fallbackModes.length > 0) {
    return fallbackModes
  }

  return provider === 'claudeCode' || provider === 'codex' ? WRITE_MODES : READ_ONLY_MODES
}

export function defaultApprovalModeFor(
  provider: ProviderKind | '' | null,
  saved?: ProjectApprovalModes | null,
  fallbackModes?: readonly ApprovalMode[] | null,
): ApprovalMode {
  if (!provider) {
    return 'readOnly'
  }

  const supported = supportedApprovalModesFor(provider, saved, fallbackModes)
  const providers = Array.isArray(saved?.providers) ? saved.providers : []
  const row = providers.find((p) => p.provider === provider)

  if (row && supported.includes(row.approvalMode)) {
    return row.approvalMode
  }

  return supported[0] ?? 'readOnly'
}

export const listProjectApprovalModes = (projectId: string) =>
  api<ProjectApprovalModes>(`/api/projects/${encodeURIComponent(projectId)}/approval-modes`)

export const setProjectApprovalMode = (
  projectId: string,
  provider: ProviderKind,
  approvalMode: ApprovalMode,
  confirmFullAccess = false,
) =>
  api<ProjectApprovalModes>(`/api/projects/${encodeURIComponent(projectId)}/approval-modes/${encodeURIComponent(provider)}`, {
    method: 'PUT',
    body: { approvalMode, confirmFullAccess },
  })
