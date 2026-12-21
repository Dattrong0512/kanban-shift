import { api } from '../../lib/api'
import type { ProviderKind } from '../providers/providerApi'

export type TerminalPermissionMode = 'default' | 'acceptEdits' | 'bypassPermissions' | 'fullAccess' | 'readOnly'
export type TerminalRole = 'code' | 'review' | 'shell'
export type TerminalKind = 'agent' | 'shell'
export type TerminalStatus = 'queued' | 'starting' | 'running' | 'exited' | 'stopped' | 'failed' | 'interrupted'
export type TerminalWaitingCode = 'waiting_slot' | 'waiting_subscription' | 'waiting_workspace'
export type TerminalChangedAction = 'queued' | 'started' | 'exited' | 'stopped' | 'handed_back' | 'failed' | 'dismissed' | 'interrupted' | 'hidden'
export type ResumeState = 'ready' | 'busy' | 'signed_out' | 'transcript_missing' | 'workspace_missing' | 'unsupported'

export interface ResumeInfo {
  state: ResumeState
  reason?: string | null
  activeTerminalId?: string | null
}

export interface ResumableSession {
  id: string
  source: 'terminal' | 'workflow'
  provider: ProviderKind
  model: string | null
  effort: string | null
  role: string
  workflowStep: string | null
  cliSessionId: string | null
  startedAt: number | null
  endedAt: number | null
  lastLine: string | null
  resume: ResumeInfo
}

export interface TerminalDescriptor {
  terminalId: string
  projectId: string
  ticketId: string
  ticketKey: string
  provider: ProviderKind
  kind?: TerminalKind
  profileId: string | null
  model: string | null
  effort: string | null
  role: TerminalRole
  isReadOnly: boolean
  permissionMode: TerminalPermissionMode
  cliSessionId: string | null
  resumedFromSessionId: string | null
  workspacePath: string | null
  codexHomePath: string | null
  status: TerminalStatus
  waitingCode: TerminalWaitingCode | null
  waitingDetail: string | null
  holdsWorkspaceLease: boolean
  exitCode: number | null
  errorDetail: string | null
  cols: number
  rows: number
  createdAt: number
  startedAt: number | null
  endedAt: number | null
  replacedTerminalId?: string | null
  hiddenAt?: number | null
  resume?: ResumeInfo | null
}

export interface StartTerminalRequest {
  kind?: TerminalKind
  provider?: ProviderKind
  profileId?: string
  model?: string
  effort?: string
  permissionMode?: TerminalPermissionMode
  role?: TerminalRole
  resumeSessionId?: string
  cliSessionId?: string
  cols?: number
  rows?: number
  replaceTerminalId?: string
}

export interface TerminalSnapshot {
  terminal: TerminalDescriptor
  scrollback: string
  modePrefix?: string | null
  transcript?: readonly { role: string; text: string }[] | null
  startOffset: number
  endOffset: number
  truncated: boolean
}

export interface TerminalOutputChunk {
  terminalId: string
  data: string
  startOffset: number
  endOffset: number
}

export interface TerminalChangedPayload {
  terminal: TerminalDescriptor
  action: TerminalChangedAction
  summary: string
}

const ACTIVE_TERMINAL_STATUSES: readonly TerminalStatus[] = ['queued', 'starting', 'running']

const PROVIDER_BY_ENUM_INDEX: readonly ProviderKind[] = ['claudeCode', 'codex', 'geminiCli']
const STATUS_BY_ENUM_INDEX: readonly TerminalStatus[] = ['queued', 'starting', 'running', 'exited', 'stopped', 'failed', 'interrupted']
const ROLE_BY_ENUM_INDEX: readonly TerminalRole[] = ['code', 'review', 'shell']
const PERMISSION_BY_ENUM_INDEX: readonly TerminalPermissionMode[] = ['default', 'acceptEdits', 'bypassPermissions', 'fullAccess', 'readOnly']

/** Defensively normalizes ProviderKind from camelCase, PascalCase, or legacy numeric enum values. */
export function normalizeProviderKind(value: unknown): ProviderKind {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < PROVIDER_BY_ENUM_INDEX.length) {
    return PROVIDER_BY_ENUM_INDEX[value]!
  }

  if (typeof value === 'string') {
    const trimmed = value.trim()

    if (trimmed === '0') {
      return 'claudeCode'
    }

    if (trimmed === '1') {
      return 'codex'
    }

    if (trimmed === '2') {
      return 'geminiCli'
    }

    const lower = trimmed.toLowerCase()

    if (lower === 'claudecode' || lower === 'claude_code' || lower === 'claude') {
      return 'claudeCode'
    }

    if (lower === 'codex') {
      return 'codex'
    }

    if (lower === 'geminicli' || lower === 'gemini_cli' || lower === 'gemini') {
      return 'geminiCli'
    }
  }

  return 'claudeCode'
}

interface TerminalStatusContext {
  startedAt?: number | null
  endedAt?: number | null
  exitCode?: number | null
  errorDetail?: string | null
}

/** Defensively normalizes TerminalStatus from camelCase, PascalCase, or legacy numeric enum values (0..6). */
function normalizeTerminalStatus(value: unknown, context?: TerminalStatusContext): TerminalStatus {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < STATUS_BY_ENUM_INDEX.length) {
    return STATUS_BY_ENUM_INDEX[value]!
  }

  if (typeof value === 'string') {
    const trimmed = value.trim()

    if (/^[0-6]$/.test(trimmed)) {
      return STATUS_BY_ENUM_INDEX[Number(trimmed)]!
    }

    const lower = trimmed.toLowerCase()

    if (lower === 'queued') {
      return 'queued'
    }

    if (lower === 'starting') {
      return 'starting'
    }

    if (lower === 'running') {
      return 'running'
    }

    if (lower === 'exited') {
      return 'exited'
    }

    if (lower === 'stopped') {
      return 'stopped'
    }

    if (lower === 'failed') {
      return 'failed'
    }

    if (lower === 'interrupted') {
      return 'interrupted'
    }
  }

  if (context) {
    if (context.errorDetail) {
      return 'failed'
    }

    if (context.exitCode !== null && context.exitCode !== undefined) {
      return 'exited'
    }

    if (context.endedAt === null || context.endedAt === undefined) {
      return context.startedAt !== null && context.startedAt !== undefined ? 'running' : 'queued'
    }
  }

  return 'stopped'
}

/** Defensively normalizes TerminalRole from string or legacy numeric enum values. */
function normalizeTerminalRole(value: unknown): TerminalRole {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < ROLE_BY_ENUM_INDEX.length) {
    return ROLE_BY_ENUM_INDEX[value]!
  }

  if (typeof value === 'string') {
    const trimmed = value.trim()

    if (trimmed === '0') {
      return 'code'
    }

    if (trimmed === '1') {
      return 'review'
    }

    if (trimmed === '2' || trimmed.toLowerCase() === 'shell') {
      return 'shell'
    }

    if (trimmed.toLowerCase() === 'review') {
      return 'review'
    }
  }

  return 'code'
}

/** Defensively normalizes TerminalKind ('agent' | 'shell'), inferring 'shell' from role when omitted. */
export function normalizeTerminalKind(value: unknown, role: TerminalRole): TerminalKind {
  if (typeof value === 'string') {
    const lower = value.trim().toLowerCase()

    if (lower === 'shell') {
      return 'shell'
    }

    if (lower === 'agent') {
      return 'agent'
    }
  }

  return role === 'shell' ? 'shell' : 'agent'
}

/** Defensively normalizes TerminalPermissionMode from string or legacy numeric enum values. */
export function normalizeTerminalPermissionMode(value: unknown): TerminalPermissionMode {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < PERMISSION_BY_ENUM_INDEX.length) {
    return PERMISSION_BY_ENUM_INDEX[value]!
  }

  if (typeof value === 'string') {
    const trimmed = value.trim()

    if (/^[0-4]$/.test(trimmed)) {
      return PERMISSION_BY_ENUM_INDEX[Number(trimmed)]!
    }

    const lower = trimmed.toLowerCase()

    if (lower === 'acceptedits' || lower === 'accept_edits') {
      return 'acceptEdits'
    }

    if (lower === 'bypasspermissions' || lower === 'bypass_permissions') {
      return 'bypassPermissions'
    }

    if (lower === 'fullaccess' || lower === 'full_access') {
      return 'fullAccess'
    }

    if (lower === 'readonly' || lower === 'read_only') {
      return 'readOnly'
    }
  }

  return 'default'
}

/** Normalizes all enum fields on a TerminalDescriptor so numeric legacy events never corrupt UI labels or status checks. */
export function normalizeTerminalDescriptor(raw: TerminalDescriptor): TerminalDescriptor {
  const record = raw as unknown as Record<string, unknown>
  const rawProvider = raw.provider ?? record.Provider
  const rawStatus = raw.status ?? record.Status
  const rawRole = raw.role ?? record.Role
  const rawKind = raw.kind ?? record.Kind
  const rawPermission = raw.permissionMode ?? record.PermissionMode
  const role = normalizeTerminalRole(rawRole)
  const kind = normalizeTerminalKind(rawKind, role)

  return {
    ...raw,
    kind,
    provider: normalizeProviderKind(rawProvider),
    status: normalizeTerminalStatus(rawStatus, {
      startedAt: raw.startedAt,
      endedAt: raw.endedAt,
      exitCode: raw.exitCode,
      errorDetail: raw.errorDetail,
    }),
    role,
    permissionMode: normalizeTerminalPermissionMode(rawPermission),
  }
}

export function isTerminalActive(status: TerminalStatus | number | string): boolean {
  return ACTIVE_TERMINAL_STATUSES.includes(normalizeTerminalStatus(status))
}

export function terminalProviderLabel(provider: ProviderKind | number | string): string {
  const normalized =
    typeof provider === 'number' || /^[0-2]$/.test(String(provider).trim())
      ? normalizeProviderKind(provider)
      : provider

  if (normalized === 'claudeCode' || String(normalized).toLowerCase() === 'claudecode') {
    return 'Claude Code'
  }

  if (normalized === 'codex' || String(normalized).toLowerCase() === 'codex') {
    return 'Codex'
  }

  if (normalized === 'geminiCli' || String(normalized).toLowerCase() === 'geminicli') {
    return 'Gemini CLI'
  }

  return String(normalized)
}

export function terminalRoleLabel(terminal: Pick<TerminalDescriptor, 'provider' | 'role' | 'isReadOnly' | 'kind'>): string {
  const role = normalizeTerminalRole(terminal.role)

  if (terminal.kind === 'shell' || role === 'shell') {
    return 'Shell'
  }

  const provider = terminalProviderLabel(terminal.provider)

  if (terminal.isReadOnly || role === 'review') {
    return `${provider} review`
  }

  return provider
}

export async function listProjectTerminals(projectId: string, includeEnded = true): Promise<TerminalDescriptor[]> {
  const list = await api<TerminalDescriptor[]>(
    `/api/projects/${encodeURIComponent(projectId)}/terminals?includeEnded=${includeEnded ? 'true' : 'false'}`,
  )
  return Array.isArray(list) ? list.map(normalizeTerminalDescriptor) : []
}

export async function listTicketTerminals(ticketId: string, includeEnded = true): Promise<TerminalDescriptor[]> {
  const list = await api<TerminalDescriptor[]>(
    `/api/tickets/${encodeURIComponent(ticketId)}/terminals?includeEnded=${includeEnded ? 'true' : 'false'}`,
  )
  return Array.isArray(list) ? list.map(normalizeTerminalDescriptor) : []
}

export async function startTerminal(ticketId: string, body: StartTerminalRequest): Promise<TerminalDescriptor> {
  const descriptor = await api<TerminalDescriptor>(`/api/tickets/${encodeURIComponent(ticketId)}/terminals`, {
    method: 'POST',
    body,
  })
  return normalizeTerminalDescriptor(descriptor)
}

export function startWorkspaceShell(
  ticketId: string,
  size?: { cols?: number; rows?: number },
): Promise<TerminalDescriptor> {
  return startTerminal(ticketId, {
    kind: 'shell',
    ...(size?.cols ? { cols: size.cols } : {}),
    ...(size?.rows ? { rows: size.rows } : {}),
  })
}

export const DEFAULT_TERMINAL_TAIL_BYTES = 512 * 1024

export async function getTerminalSnapshot(
  terminalId: string,
  afterOffset?: number,
  tailBytes?: number,
): Promise<TerminalSnapshot> {
  const params = new URLSearchParams()

  if (afterOffset !== undefined) {
    params.set('afterOffset', String(afterOffset))
  }

  if (tailBytes !== undefined && tailBytes > 0) {
    params.set('tailBytes', String(tailBytes))
  }

  const query = params.size > 0 ? `?${params.toString()}` : ''
  const snapshot = await api<TerminalSnapshot>(`/api/terminals/${encodeURIComponent(terminalId)}${query}`)
  return {
    ...snapshot,
    terminal: normalizeTerminalDescriptor(snapshot.terminal),
  }
}

export function sendTerminalInput(terminalId: string, data: string): Promise<void> {
  return api<void>(`/api/terminals/${encodeURIComponent(terminalId)}/input`, {
    method: 'POST',
    body: { data },
  })
}

export function resizeTerminal(terminalId: string, cols: number, rows: number): Promise<void> {
  return api<void>(`/api/terminals/${encodeURIComponent(terminalId)}/resize`, {
    method: 'POST',
    body: { cols, rows },
  })
}

export async function stopTerminal(terminalId: string, reason?: string): Promise<TerminalDescriptor> {
  const descriptor = await api<TerminalDescriptor>(`/api/terminals/${encodeURIComponent(terminalId)}/stop`, {
    method: 'POST',
    body: reason ? { reason } : {},
  })
  return normalizeTerminalDescriptor(descriptor)
}

/** Stops the PTY if active and removes the terminal from the backend list, falling back to POST /stop if needed. */
export async function dismissTerminal(terminalId: string): Promise<void> {
  try {
    await api<void>(`/api/terminals/${encodeURIComponent(terminalId)}`, {
      method: 'DELETE',
    })
  } catch {
    await stopTerminal(terminalId, 'dismissed').catch(() => undefined)
  }
}

export async function handBackTerminal(terminalId: string): Promise<TerminalDescriptor> {
  const descriptor = await api<TerminalDescriptor>(`/api/terminals/${encodeURIComponent(terminalId)}/hand-back`, {
    method: 'POST',
    body: {},
  })
  return normalizeTerminalDescriptor(descriptor)
}

/** Hides an active terminal tab without killing its PTY ("Keep running"). */
export async function hideTerminal(terminalId: string): Promise<TerminalDescriptor> {
  const descriptor = await api<TerminalDescriptor>(`/api/terminals/${encodeURIComponent(terminalId)}/hide`, {
    method: 'POST',
    body: {},
  })
  return normalizeTerminalDescriptor(descriptor)
}

export async function showTerminal(terminalId: string): Promise<TerminalDescriptor> {
  return normalizeTerminalDescriptor(await api<TerminalDescriptor>(`/api/terminals/${encodeURIComponent(terminalId)}/show`, {
    method: 'POST',
    body: {},
  }))
}

/** Lists merged resumable terminal and workflow sessions with server-assessed resume state. */
export async function listResumableSessions(ticketId: string): Promise<ResumableSession[]> {
  const list = await api<ResumableSession[]>(`/api/tickets/${encodeURIComponent(ticketId)}/resumable-sessions`)
  return Array.isArray(list)
    ? list.map((item) => ({
        ...item,
        provider: normalizeProviderKind(item.provider),
      }))
    : []
}
