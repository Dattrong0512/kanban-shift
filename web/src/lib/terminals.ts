import { api } from './api'
import type { ProviderKind } from './providers'

export type TerminalPermissionMode = 'default' | 'acceptEdits' | 'bypassPermissions' | 'fullAccess' | 'readOnly'
export type TerminalRole = 'code' | 'review'
export type TerminalStatus = 'queued' | 'starting' | 'running' | 'exited' | 'stopped' | 'failed'
export type TerminalWaitingCode = 'waiting_slot' | 'waiting_subscription' | 'waiting_workspace'
export type TerminalChangedAction = 'queued' | 'started' | 'exited' | 'stopped' | 'handed_back' | 'failed'

export interface TerminalDescriptor {
  terminalId: string
  projectId: string
  ticketId: string
  ticketKey: string
  provider: ProviderKind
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
}

export interface StartTerminalRequest {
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
}

export interface TerminalSnapshot {
  terminal: TerminalDescriptor
  scrollback: string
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

export function isTerminalActive(status: TerminalStatus): boolean {
  return ACTIVE_TERMINAL_STATUSES.includes(status)
}

export function terminalProviderLabel(provider: ProviderKind | string): string {
  if (provider === 'claudeCode') {
    return 'Claude Code'
  }

  if (provider === 'codex') {
    return 'Codex'
  }

  if (provider === 'geminiCli') {
    return 'Gemini CLI'
  }

  return provider
}

export function terminalRoleLabel(terminal: Pick<TerminalDescriptor, 'provider' | 'role' | 'isReadOnly'>): string {
  const provider = terminalProviderLabel(terminal.provider)

  if (terminal.isReadOnly || terminal.role === 'review') {
    return `${provider} review`
  }

  return provider
}

export function terminalTabTitle(terminal: Pick<TerminalDescriptor, 'ticketKey' | 'provider' | 'role' | 'isReadOnly'>): string {
  return `${terminal.ticketKey} · ${terminalRoleLabel(terminal)}`
}

export function listProjectTerminals(projectId: string, includeEnded = true): Promise<TerminalDescriptor[]> {
  return api<TerminalDescriptor[]>(
    `/api/projects/${encodeURIComponent(projectId)}/terminals?includeEnded=${includeEnded ? 'true' : 'false'}`,
  )
}

export function listTicketTerminals(ticketId: string, includeEnded = true): Promise<TerminalDescriptor[]> {
  return api<TerminalDescriptor[]>(
    `/api/tickets/${encodeURIComponent(ticketId)}/terminals?includeEnded=${includeEnded ? 'true' : 'false'}`,
  )
}

export function startTerminal(ticketId: string, body: StartTerminalRequest): Promise<TerminalDescriptor> {
  return api<TerminalDescriptor>(`/api/tickets/${encodeURIComponent(ticketId)}/terminals`, {
    method: 'POST',
    body,
  })
}

export function getTerminalSnapshot(terminalId: string, afterOffset?: number): Promise<TerminalSnapshot> {
  const query = afterOffset !== undefined ? `?afterOffset=${encodeURIComponent(String(afterOffset))}` : ''
  return api<TerminalSnapshot>(`/api/terminals/${encodeURIComponent(terminalId)}${query}`)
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

export function stopTerminal(terminalId: string, reason?: string): Promise<TerminalDescriptor> {
  return api<TerminalDescriptor>(`/api/terminals/${encodeURIComponent(terminalId)}/stop`, {
    method: 'POST',
    body: reason ? { reason } : {},
  })
}

export function handBackTerminal(terminalId: string): Promise<TerminalDescriptor> {
  return api<TerminalDescriptor>(`/api/terminals/${encodeURIComponent(terminalId)}/hand-back`, {
    method: 'POST',
    body: {},
  })
}
