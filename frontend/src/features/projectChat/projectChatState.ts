import type { EventEnvelope } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import type { ApprovalMode } from '../agents/approvals'
import type { Session, SessionEvent, SessionMessage } from '../agents/sessionApi'
import { filterVisibleModels, findCatalogModel } from '../providers/ModelEffortPicker'
import type { ProviderKind, ProviderStatus } from '../providers/providerApi'
import { readReportedContextWindow } from './projectChatApi'

export type ProjectChatView = 'chat' | 'terminal'

export interface PersistedProjectChatState {
  provider: ProviderKind
  model: string | null
  effort: string | null
  approvalMode: ApprovalMode
  draft: string
  selectionStart: number
  selectionEnd: number
  view: ProjectChatView
  sessionId: string | null
}

export const STORAGE_PREFIX = 'kanbanshift.projectChat.v1.'

const DEFAULT_STATE: PersistedProjectChatState = {
  provider: 'claudeCode',
  model: null,
  effort: null,
  approvalMode: 'ask',
  draft: '',
  selectionStart: 0,
  selectionEnd: 0,
  view: 'chat',
  sessionId: null,
}

const VALID_PROVIDERS = new Set<ProviderKind>(['claudeCode', 'codex', 'geminiCli'])
const VALID_APPROVAL_MODES = new Set<ApprovalMode>(['ask', 'autoEdits', 'fullAccess', 'readOnly'])

export function loadProjectChatState(projectId: string): PersistedProjectChatState {
  try {
    const raw = localStorage.getItem(`${STORAGE_PREFIX}${projectId}`)

    if (!raw) {
      return { ...DEFAULT_STATE }
    }

    const parsed = JSON.parse(raw) as Partial<PersistedProjectChatState>
    const provider = parsed.provider && VALID_PROVIDERS.has(parsed.provider) ? parsed.provider : DEFAULT_STATE.provider
    const approvalMode =
      parsed.approvalMode && VALID_APPROVAL_MODES.has(parsed.approvalMode)
        ? parsed.approvalMode
        : DEFAULT_STATE.approvalMode
    const draft = typeof parsed.draft === 'string' ? parsed.draft : ''
    const maxLen = draft.length
    const selectionStart =
      typeof parsed.selectionStart === 'number' && Number.isFinite(parsed.selectionStart)
        ? Math.max(0, Math.min(maxLen, Math.floor(parsed.selectionStart)))
        : maxLen
    const selectionEnd =
      typeof parsed.selectionEnd === 'number' && Number.isFinite(parsed.selectionEnd)
        ? Math.max(selectionStart, Math.min(maxLen, Math.floor(parsed.selectionEnd)))
        : selectionStart

    return {
      provider,
      model: typeof parsed.model === 'string' && parsed.model.trim().length > 0 ? parsed.model.trim() : null,
      effort: typeof parsed.effort === 'string' && parsed.effort.trim().length > 0 ? parsed.effort.trim() : null,
      approvalMode,
      draft,
      selectionStart,
      selectionEnd,
      view: parsed.view === 'terminal' ? 'terminal' : 'chat',
      sessionId: typeof parsed.sessionId === 'string' && parsed.sessionId.trim().length > 0 ? parsed.sessionId : null,
    }
  } catch {
    return { ...DEFAULT_STATE }
  }
}

export function saveProjectChatState(projectId: string, state: PersistedProjectChatState): void {
  try {
    localStorage.setItem(`${STORAGE_PREFIX}${projectId}`, JSON.stringify(state))
  } catch {
    // Storage unavailable (private browsing or quota exceeded).
  }
}

export function formatContextTokens(tokens: number | null | undefined): string | null {
  if (typeof tokens !== 'number' || !Number.isFinite(tokens) || tokens <= 0) {
    return null
  }

  if (tokens >= 1_000_000) {
    const millions = tokens / 1_000_000
    const formatted = Number.isInteger(millions) ? String(millions) : millions.toFixed(1).replace(/\.0$/, '')
    return `${formatted}M context`
  }

  if (tokens >= 1_000) {
    const thousands = Math.round(tokens / 1_000)
    return `${thousands}k context`
  }

  return `${Math.floor(tokens)} context`
}

export function isDuplicateProjectName(project: Project, projects: readonly Project[]): boolean {
  const target = project.name.trim().toLowerCase()
  let matches = 0

  for (const item of projects) {
    if (item.name.trim().toLowerCase() === target) {
      matches += 1
    }

    if (matches > 1) {
      return true
    }
  }

  return false
}

export function parentFolderName(repoPath: string): string {
  const normalized = repoPath.replace(/[\\/]+$/, '')
  const parts = normalized.split(/[\\/]+/).filter(Boolean)

  if (parts.length < 2) {
    return repoPath
  }

  return `${parts[parts.length - 2]}/${parts[parts.length - 1]}`
}

export function disambiguateProjectLabel(project: Project, projects: readonly Project[]): string {
  if (!isDuplicateProjectName(project, projects)) {
    return project.name
  }

  return parentFolderName(project.repoPath)
}

export function filterProjectsByQuery(projects: readonly Project[], query: string): Project[] {
  const normalized = query.trim().toLowerCase()

  if (!normalized) {
    return [...projects]
  }

  const slashNormalized = normalized.replace(/\\/g, '/')

  return projects.filter((item) => {
    const nameMatch = item.name.toLowerCase().includes(normalized)
    const pathLower = item.repoPath.toLowerCase()
    const pathMatch = pathLower.includes(normalized) || pathLower.replace(/\\/g, '/').includes(slashNormalized)
    return nameMatch || pathMatch
  })
}

export interface ModelAvailability {
  missing: boolean
  savedModel: string | null
  contextTokens: number | null
  resolvedEfforts: readonly string[]
}

/**
 * CLI-02: Checks whether the user's saved model still exists in the CLI's reported list.
 * Never silently downgrades the saved model or escalates permissions when missing.
 */
export function evaluateModelAvailability(
  provider: ProviderKind,
  savedModel: string | null,
  providers: readonly ProviderStatus[],
): ModelAvailability {
  const status = providers.find((item) => item.kind === provider)

  if (!status || !status.installed) {
    return {
      missing: false,
      savedModel,
      contextTokens: null,
      resolvedEfforts: [],
    }
  }

  const visible = filterVisibleModels(status.models, status.kind)

  if (visible.length === 0) {
    return {
      missing: false,
      savedModel,
      contextTokens: null,
      resolvedEfforts: [],
    }
  }

  const trimmed = savedModel?.trim() ?? ''

  if (trimmed.length === 0) {
    const fallback = visible.find((m) => m.isDefault) ?? visible[0]
    return {
      missing: false,
      savedModel: null,
      contextTokens: readReportedContextWindow(fallback),
      resolvedEfforts: fallback?.efforts ?? [],
    }
  }

  const matched = findCatalogModel(visible, trimmed)

  if (!matched) {
    return {
      missing: true,
      savedModel: trimmed,
      contextTokens: null,
      resolvedEfforts: [],
    }
  }

  return {
    missing: false,
    savedModel: matched.id,
    contextTokens: readReportedContextWindow(matched),
    resolvedEfforts: matched.efforts ?? [],
  }
}

export interface CliPromptGate {
  blocked: boolean
  reason: 'terminal_dialog' | 'approval' | null
  detail: string | null
}

const TERMINAL_DIALOG_CODES = new Set([
  'answer_in_terminal',
  'trust_required',
  'startup_question',
  'permission_required',
])

const PROMPT_READY_CODES = new Set(['prompt_ready', 'ready_for_prompt'])

/**
 * D42 / CHAT-02: Ensures messages are only sent when the CLI is waiting for a prompt.
 * Never auto-answers trust requests, startup questions, or permission prompts.
 */
export function evaluateCliPromptGate(
  session: Session | null,
  events: readonly SessionEvent[],
): CliPromptGate {
  if (!session) {
    return { blocked: false, reason: null, detail: null }
  }

  const ordered = [...events].sort((a, b) => a.seq - b.seq)
  let terminalDialogDetail: string | null = null
  let terminalDialogActive = false
  const pendingApprovalIds = new Set<string>()

  for (const ev of ordered) {
    const data = ev.data ?? {}

    if (ev.type === 'notice') {
      const code = typeof data.code === 'string' ? data.code : ''

      if (TERMINAL_DIALOG_CODES.has(code)) {
        terminalDialogActive = true
        terminalDialogDetail =
          typeof data.text === 'string' && data.text.trim().length > 0
            ? data.text.trim()
            : typeof data.message === 'string' && data.message.trim().length > 0
              ? data.message.trim()
              : null
      } else if (PROMPT_READY_CODES.has(code)) {
        terminalDialogActive = false
        terminalDialogDetail = null
      }
    } else if (ev.type === 'approvalRequested' && typeof data.requestId === 'string') {
      pendingApprovalIds.add(data.requestId)
    } else if (ev.type === 'approvalResolved' && typeof data.requestId === 'string') {
      pendingApprovalIds.delete(data.requestId)
    } else if (ev.type === 'turnCompleted') {
      terminalDialogActive = false
      terminalDialogDetail = null
    }
  }

  if (terminalDialogActive) {
    return {
      blocked: true,
      reason: 'terminal_dialog',
      detail: terminalDialogDetail,
    }
  }

  if (session.status === 'awaitingApproval' || pendingApprovalIds.size > 0 || Boolean(session.pendingApproval)) {
    return {
      blocked: true,
      reason: 'approval',
      detail: session.pendingApproval?.description ?? null,
    }
  }

  return { blocked: false, reason: null, detail: null }
}

/** Merges D18 session events by monotonic sequence number without duplicates. */
export function mergeEventsBySeq(
  existing: readonly SessionEvent[],
  incoming: readonly SessionEvent[],
): SessionEvent[] {
  const bySeq = new Map<number, SessionEvent>()

  for (const ev of existing) {
    if (ev.seq > 0) {
      bySeq.set(ev.seq, ev)
    }
  }

  for (const ev of incoming) {
    if (ev.seq > 0 && !bySeq.has(ev.seq)) {
      bySeq.set(ev.seq, ev)
    }
  }

  return Array.from(bySeq.values()).sort((a, b) => a.seq - b.seq)
}

export function isMatchingProjectSessionEvent(
  event: EventEnvelope,
  projectId: string,
  sessionId: string | null,
): boolean {
  if (event.projectId && event.projectId !== projectId) {
    return false
  }

  if (sessionId && event.sessionId && event.sessionId !== sessionId) {
    return false
  }

  return true
}

export function insertTextAtSelection(
  current: string,
  selectionStart: number,
  selectionEnd: number,
  inserted: string,
): { text: string; cursor: number } {
  const start = Math.max(0, Math.min(current.length, selectionStart))
  const end = Math.max(start, Math.min(current.length, selectionEnd))
  const text = `${current.slice(0, start)}${inserted}${current.slice(end)}`
  return { text, cursor: start + inserted.length }
}

export function pickLatestProjectSession(
  sessions: readonly Session[],
  preferredSessionId: string | null,
): Session | null {
  const projectOnly = sessions.filter((s) => !s.ticketId && !s.workflowStep)

  if (projectOnly.length === 0) {
    return null
  }

  if (preferredSessionId) {
    const preferred = projectOnly.find((s) => s.id === preferredSessionId)

    if (preferred) {
      return preferred
    }
  }

  const sorted = [...projectOnly].sort((a, b) => (b.createdAt - a.createdAt) || b.id.localeCompare(a.id))
  return sorted[0] ?? null
}

/** Filters malformed session messages whose content is not a string to prevent timeline crashes. */
export function sanitizeSessionMessages(raw: unknown): SessionMessage[] {
  if (!Array.isArray(raw)) {
    return []
  }

  const safe: SessionMessage[] = []

  for (const item of raw) {
    if (!item || typeof item !== 'object') {
      continue
    }

    const record = item as Partial<SessionMessage>

    if (
      typeof record.id !== 'string' ||
      (record.role !== 'user' && record.role !== 'assistant') ||
      typeof record.content !== 'string' ||
      typeof record.seq !== 'number'
    ) {
      continue
    }

    safe.push({
      id: record.id,
      seq: record.seq,
      seqLast: typeof record.seqLast === 'number' ? record.seqLast : record.seq,
      role: record.role,
      content: record.content,
      status: record.status === 'queued' || record.status === 'partial' || record.status === 'complete'
        ? record.status
        : 'complete',
      createdAt: typeof record.createdAt === 'number' ? record.createdAt : 0,
      completedAt: typeof record.completedAt === 'number' ? record.completedAt : null,
    })
  }

  return safe
}

/** Filters malformed session events to keep sequence merging and rendering safe. */
export function sanitizeSessionEvents(raw: unknown): SessionEvent[] {
  if (!Array.isArray(raw)) {
    return []
  }

  const safe: SessionEvent[] = []

  for (const item of raw) {
    if (!item || typeof item !== 'object') {
      continue
    }

    const record = item as Partial<SessionEvent>

    if (typeof record.seq !== 'number' || typeof record.type !== 'string') {
      continue
    }

    safe.push({
      seq: record.seq,
      type: record.type,
      at: typeof record.at === 'number' ? record.at : 0,
      data: record.data && typeof record.data === 'object' && !Array.isArray(record.data)
        ? (record.data as Record<string, unknown>)
        : {},
    })
  }

  return safe
}
