import {
  Suspense,
  useCallback,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent,
  type ReactNode,
} from 'react'
import {
  AlertTriangle,
  FileCode,
  Hand,
  Loader2,
  MessageSquarePlus,
  Plus,
  RotateCcw,
  Square,
  Terminal,
  Wrench,
  XCircle,
} from 'lucide-react'
import { ApiError, apiErrorMessage } from '../../lib/api'
import { formatMessage } from '../../lib/i18n'
import { preloadable } from '../../lib/preloadable'
import { useRealtime, useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { useLanguage } from '../../lib/useLanguage'
import { Button } from '../../shared/ui/Button'
import { FullAccessConfirmDialog } from '../../shared/ui/FullAccessConfirmDialog'
import { LazyMarkdown, preloadMarkdown } from '../../shared/ui/LazyMarkdown'
import { LoadingState } from '../../shared/ui/LoadingState'
import enCatalog from '../../../locales/projectChat/en.json'
import viCatalog from '../../../locales/projectChat/vi.json'
import {
  listProjectApprovalModes,
  supportedApprovalModesFor,
  type ApprovalMode,
  type ProjectApprovalModes,
} from '../agents/approvals'
import {
  extractPendingApproval,
  isActive,
  type ApprovalChoice,
  type Session,
  type SessionEvent,
  type SessionMessage,
} from '../agents/sessionApi'
import { listSlashCommands, type SlashCommand, type SlashCommandAppAction } from '../chat/chatApi'
import { buildChatTimeline, buildDisplayTimeline, type ChatDisplayEntry } from '../chat/chatStreamModel'
import { PermissionModePopover } from '../chat/PermissionModePopover'
import { SlashCommandMenu } from '../chat/SlashCommandMenu'
import { listProviders, type ProviderStatus } from '../providers/providerApi'
import { ApprovalCard } from '../workflow/ApprovalCard'
import { ProjectAgentPicker, type ProjectAgentSelection } from './ProjectAgentPicker'
import { ProjectFolderMenu } from './ProjectFolderMenu'
import {
  getProjectSession,
  getProjectSessionEvents,
  interruptProjectSession,
  listProjectSessions,
  resolveProjectApproval,
  sendProjectSessionMessage,
  startProjectSession,
  updateProjectSessionApprovalMode,
  updateProjectSessionSettings,
  type ProjectEnvironmentOption,
} from './projectChatApi'
import {
  evaluateCliPromptGate,
  evaluateModelAvailability,
  insertTextAtSelection,
  isMatchingProjectSessionEvent,
  loadProjectChatState,
  mergeEventsBySeq,
  pickLatestProjectSession,
  sanitizeSessionEvents,
  sanitizeSessionMessages,
  saveProjectChatState,
  type PersistedProjectChatState,
  type ProjectChatView,
} from './projectChatState'
import './projectChat.css'

const ProjectChatTerminalPane = preloadable(() =>
  import('./ProjectChatTerminalPane').then((m) => ({ default: m.ProjectChatTerminalPane })),
)
const ProjectFileMentionMenu = preloadable(() =>
  import('./ProjectFileMentionMenu').then((m) => ({ default: m.ProjectFileMentionMenu })),
)

export interface ProjectChatMicSlotProps {
  disabled: boolean
  projectId: string
  sessionId: string | null
  onInsertTranscript: (text: string, expectedSessionId?: string | null) => void
  onRecordingChange: (recording: boolean) => void
}

export interface ProjectChatProps {
  project: Project
  projects: Project[]
  onSelectProject: (project: Project) => void
  onAddProject: () => void
  /** Optional independent microphone controls slotted in later (no mic runtime in this task). */
  renderMicControl?: (slot: ProjectChatMicSlotProps) => ReactNode
  /** Prevents Enter from sending while an external microphone control is actively recording. */
  isMicRecording?: boolean
  /** Optional hook for delegating to an external terminal view. */
  onOpenTerminal?: (context: { project: Project; session: Session | null }) => void
  /** Optional SignalR realtime instance; falls back to RealtimeContext. */
  realtime?: Realtime | null
  /** Optional real environments supported by the host. Hidden when omitted or empty. */
  environments?: readonly ProjectEnvironmentOption[]
  selectedEnvironmentId?: string | null
  onSelectEnvironment?: (environmentId: string) => void
}

function filterSlashCommands(commands: readonly SlashCommand[], query: string): SlashCommand[] {
  const normalized = query.trim().toLowerCase()

  if (!normalized) {
    return [...commands]
  }

  const prefix: SlashCommand[] = []
  const contains: SlashCommand[] = []

  for (const command of commands) {
    const name = command.name.toLowerCase()

    if (name.startsWith(normalized)) {
      prefix.push(command)
    } else if (name.includes(normalized)) {
      contains.push(command)
    }
  }

  return [...prefix, ...contains]
}

function TranscriptEntry({ entry }: { entry: ChatDisplayEntry }) {
  if (entry.kind === 'user') {
    return (
      <div className="flex justify-end">
        <div className="max-w-[85%] rounded-2xl bg-shell-hover px-3.5 py-2 text-ui whitespace-pre-wrap break-words text-foreground">
          {entry.text}
        </div>
      </div>
    )
  }

  if (entry.kind === 'assistant') {
    return (
      <div className="flex flex-col gap-1 text-ui leading-relaxed text-foreground">
        <LazyMarkdown text={entry.text} />
        {entry.streaming && (
          <span className="inline-flex items-center gap-1.5 text-meta text-muted-foreground" role="status">
            <Loader2 aria-hidden="true" className="size-3 animate-spin motion-reduce:animate-none" />
            <span>Working…</span>
          </span>
        )}
      </div>
    )
  }

  if (entry.kind === 'notice') {
    return (
      <p className="text-meta text-muted-foreground">{entry.text}</p>
    )
  }

  if (entry.kind === 'error') {
    return (
      <div role="alert" className="flex items-start gap-2 rounded-control border border-danger/40 bg-card px-3 py-2 text-meta text-danger">
        <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
        <span>{entry.message}</span>
      </div>
    )
  }

  if (entry.kind === 'tool') {
    return (
      <div className="flex items-center gap-2 text-meta text-muted-foreground">
        <Wrench aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="truncate font-mono text-code">{entry.summary}</span>
      </div>
    )
  }

  if (entry.kind === 'toolGroup') {
    return (
      <div className="flex items-center gap-2 text-meta text-muted-foreground">
        <Wrench aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="truncate">{entry.label}</span>
      </div>
    )
  }

  return null
}

/**
 * Calm single-agent project chat (D42, D44) with per-project draft/cursor/model isolation,
 * D42 prompt gating, shared Chat <-> Terminal switching, and SignalR reconnect recovery.
 */
export function ProjectChat(props: ProjectChatProps) {
  return <ProjectChatInner key={props.project.id} {...props} />
}

function ProjectChatInner({
  project,
  projects,
  onSelectProject,
  onAddProject,
  renderMicControl,
  isMicRecording = false,
  onOpenTerminal,
  realtime: realtimeProp,
  environments,
  selectedEnvironmentId,
  onSelectEnvironment,
}: ProjectChatProps) {
  const contextRealtime = useRealtime()
  const realtime = realtimeProp !== undefined ? realtimeProp : contextRealtime
  const language = useLanguage()
  const composerPlaceholder = formatMessage(
    enCatalog,
    language === 'vi' ? viCatalog : enCatalog,
    'projectChat.placeholder',
  )

  const [state, setState] = useState<PersistedProjectChatState>(() => loadProjectChatState(project.id))
  const [slotMicRecording, setSlotMicRecording] = useState(false)
  const [transcriptInsertSeq, setTranscriptInsertSeq] = useState(0)

  const [providers, setProviders] = useState<ProviderStatus[]>([])
  const [approvalDefaults, setApprovalDefaults] = useState<ProjectApprovalModes | null>(null)
  const [session, setSession] = useState<Session | null>(null)
  const [messages, setMessages] = useState<SessionMessage[]>([])
  const [events, setEvents] = useState<SessionEvent[]>([])
  const [slashCommands, setSlashCommands] = useState<SlashCommand[]>([])
  const [slashLoadedKey, setSlashLoadedKey] = useState<string | null>(null)
  const [slashIndex, setSlashIndex] = useState(0)
  const [dismissedSlashText, setDismissedSlashText] = useState<string | null>(null)
  const [contextMenuOpen, setContextMenuOpen] = useState(false)
  const [fileMenuOpen, setFileMenuOpen] = useState(false)
  const [agentPickerOpen, setAgentPickerOpen] = useState(false)
  const [permissionOpen, setPermissionOpen] = useState(false)
  const [fullAccessConfirmOpen, setFullAccessConfirmOpen] = useState(false)
  const [pendingFullAccess, setPendingFullAccess] = useState(false)
  const [busy, setBusy] = useState(false)
  const [approvalBusyId, setApprovalBusyId] = useState<string | null>(null)
  const [errorMessage, setErrorMessage] = useState<string | null>(null)
  const [statusNotice, setStatusNotice] = useState<string | null>(null)

  const slashListboxId = useId()
  const slashOptionPrefix = useId()
  const textareaRef = useRef<HTMLTextAreaElement>(null)
  const contextMenuRef = useRef<HTMLDivElement>(null)
  const composingRef = useRef(false)
  const submittingRef = useRef(false)
  const restoreSelectionRef = useRef<{ start: number; end: number } | null>(null)
  const appliedInsertSeqRef = useRef(0)
  const hasRestoredMountCursorRef = useRef(false)
  const activeProjectIdRef = useRef(project.id)
  const sessionRef = useRef<Session | null>(null)
  const eventsRef = useRef<SessionEvent[]>([])
  const activeSessionId = session?.id ?? null

  useEffect(() => {
    activeProjectIdRef.current = project.id
  }, [project.id])

  useEffect(() => {
    sessionRef.current = session
  }, [session])

  useEffect(() => {
    eventsRef.current = events
  }, [events])

  const updateState = useCallback(
    (updater: (prev: PersistedProjectChatState) => PersistedProjectChatState) => {
      const targetProjectId = project.id
      setState((current) => {
        const next = updater(current)
        saveProjectChatState(targetProjectId, next)
        return next
      })
    },
    [project.id],
  )

  const restoreTextareaFocus = useCallback((cursor?: { start: number; end: number }) => {
    const target = cursor ?? restoreSelectionRef.current ?? {
      start: state.selectionStart,
      end: state.selectionEnd,
    }
    restoreSelectionRef.current = target
    const el = textareaRef.current

    if (!el) {
      return
    }

    el.focus()
    const maxLen = el.value.length
    const start = Math.max(0, Math.min(maxLen, target.start))
    const end = Math.max(start, Math.min(maxLen, target.end))
    el.setSelectionRange(start, end)
  }, [state.selectionStart, state.selectionEnd])

  useLayoutEffect(() => {
    if (state.view !== 'chat') {
      return
    }

    const el = textareaRef.current

    if (!el) {
      return
    }

    const hasNewTranscriptInsert = transcriptInsertSeq > appliedInsertSeqRef.current
    const pending =
      hasNewTranscriptInsert
        ? { start: state.selectionStart, end: state.selectionEnd }
        : restoreSelectionRef.current ??
          (!hasRestoredMountCursorRef.current
            ? { start: state.selectionStart, end: state.selectionEnd }
            : null)

    if (!pending) {
      return
    }

    hasRestoredMountCursorRef.current = true
    appliedInsertSeqRef.current = transcriptInsertSeq
    const maxLen = el.value.length
    const start = Math.max(0, Math.min(maxLen, pending.start))
    const end = Math.max(start, Math.min(maxLen, pending.end))
    el.setSelectionRange(start, end)
    restoreSelectionRef.current = null
  }, [state.view, state.draft, state.selectionStart, state.selectionEnd, transcriptInsertSeq])

  useEffect(() => {
    void preloadMarkdown()
  }, [])

  // Load providers once.
  useEffect(() => {
    let cancelled = false
    listProviders()
      .then((list) => {
        if (!cancelled && Array.isArray(list)) {
          setProviders(list)
        }
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [])

  // Load approval defaults & restore latest project session for this project id.
  useEffect(() => {
    const controller = new AbortController()
    const targetProjectId = project.id
    const persisted = loadProjectChatState(targetProjectId)

    listProjectApprovalModes(targetProjectId)
      .then((defaults) => {
        if (!controller.signal.aborted && activeProjectIdRef.current === targetProjectId) {
          setApprovalDefaults(defaults)
        }
      })
      .catch(() => undefined)

    listProjectSessions(targetProjectId, controller.signal)
      .then(async (list) => {
        if (controller.signal.aborted || activeProjectIdRef.current !== targetProjectId) {
          return
        }

        const chosen = pickLatestProjectSession(list, persisted.sessionId)

        if (!chosen) {
          return
        }

        const detail = await getProjectSession(targetProjectId, chosen.id, controller.signal)

        if (controller.signal.aborted || activeProjectIdRef.current !== targetProjectId) {
          return
        }

        const safeMessages = sanitizeSessionMessages(detail.messages)
        const safeEvents = sanitizeSessionEvents(detail.events)
        setSession(detail.session)
        sessionRef.current = detail.session
        setMessages(safeMessages)
        setEvents(safeEvents)
        eventsRef.current = safeEvents
      })
      .catch((error: unknown) => {
        if (controller.signal.aborted || activeProjectIdRef.current !== targetProjectId) {
          return
        }

        if (error instanceof ApiError && error.status === 404) {
          return
        }

        setErrorMessage(apiErrorMessage(error, 'Could not load project chat history.'))
      })

    return () => {
      controller.abort()
    }
  }, [project.id])

  // Load slash commands when typing `/` in the composer.
  const slashMatch = /^\/([^\s]*)$/.exec(state.draft)
  const slashKey = `${project.id}:${state.provider}`

  useEffect(() => {
    if (!slashMatch || slashLoadedKey === slashKey) {
      return undefined
    }

    const controller = new AbortController()
    listSlashCommands(project.id, state.provider, null, controller.signal)
      .then((list) => {
        if (!controller.signal.aborted) {
          setSlashCommands(list)
          setSlashLoadedKey(slashKey)
        }
      })
      .catch(() => undefined)

    return () => {
      controller.abort()
    }
  }, [slashMatch, slashLoadedKey, slashKey, project.id, state.provider])

  // Close compact context menu on outside click or Escape.
  useEffect(() => {
    if (!contextMenuOpen) {
      return undefined
    }

    const handleMouseDown = (event: MouseEvent) => {
      if (contextMenuRef.current && !contextMenuRef.current.contains(event.target as Node)) {
        setContextMenuOpen(false)
      }
    }

    const handleKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        setContextMenuOpen(false)
        restoreTextareaFocus()
      }
    }

    document.addEventListener('mousedown', handleMouseDown)
    document.addEventListener('keydown', handleKeyDown)
    return () => {
      document.removeEventListener('mousedown', handleMouseDown)
      document.removeEventListener('keydown', handleKeyDown)
    }
  }, [contextMenuOpen, restoreTextareaFocus])

  // Replay missed events on SignalR reconnect (D18, TERM-02). Never auto-replays commands or approvals.
  const replayAfterReconnect = useCallback(async () => {
    const current = sessionRef.current
    const targetProjectId = activeProjectIdRef.current

    if (!current) {
      return
    }

    const maxEventSeq = eventsRef.current.reduce((max, item) => Math.max(max, item.seq), 0)
    const afterSeq = Math.max(current.lastSeq ?? 0, maxEventSeq)

    try {
      const response = await getProjectSessionEvents(targetProjectId, current.id, afterSeq)

      if (activeProjectIdRef.current !== targetProjectId || sessionRef.current?.id !== current.id) {
        return
      }

      const isObjectReplay = !Array.isArray(response) && Boolean(response && typeof response === 'object')
      const gap = isObjectReplay ? Boolean((response as { gap?: boolean; truncated?: boolean }).gap || (response as { truncated?: boolean }).truncated) : false

      if (gap) {
        const snapshot = await getProjectSession(targetProjectId, current.id)

        if (activeProjectIdRef.current !== targetProjectId || sessionRef.current?.id !== current.id) {
          return
        }

        const safeMessages = sanitizeSessionMessages(snapshot.messages)
        const safeEvents = sanitizeSessionEvents(snapshot.events)
        setSession(snapshot.session)
        setMessages(safeMessages)
        setEvents(safeEvents)
        eventsRef.current = safeEvents
        return
      }

      const incoming = sanitizeSessionEvents(
        Array.isArray(response)
          ? response
          : Array.isArray((response as { events?: SessionEvent[] }).events)
            ? (response as { events: SessionEvent[] }).events
            : [],
      )

      if (incoming.length > 0) {
        setEvents((prev) => mergeEventsBySeq(prev, incoming))
      }
    } catch {
      // Keep current state intact if reconnect replay fails transiently.
    }
  }, [])

  const handleRealtimeBatch = useCallback(
    (batch?: EventEnvelope[]) => {
      if (batch === undefined) {
        void replayAfterReconnect()
        return
      }

      const targetProjectId = activeProjectIdRef.current
      const activeId = sessionRef.current?.id ?? null

      for (const envelope of batch) {
        if (!isMatchingProjectSessionEvent(envelope, targetProjectId, activeId)) {
          continue
        }

        if (envelope.type === 'SessionEvent') {
          const payload = envelope.payload as Partial<SessionEvent> | null
          if (!payload || typeof payload.seq !== 'number' || typeof payload.type !== 'string') {
            continue
          }

          if (!activeId || (envelope.sessionId && envelope.sessionId !== activeId)) {
            continue
          }

          const ev: SessionEvent = {
            seq: payload.seq,
            type: payload.type,
            at: typeof payload.at === 'number' ? payload.at : envelope.at,
            data: payload.data && typeof payload.data === 'object' ? (payload.data as Record<string, unknown>) : {},
          }
          setEvents((prev) => mergeEventsBySeq(prev, [ev]))
        } else if (envelope.type === 'SessionChanged') {
          const payload = envelope.payload as { session?: Session } | Session | null
          const next = payload && typeof payload === 'object' && 'session' in payload && payload.session
            ? payload.session
            : (payload as Session | null)

          if (!next || typeof next.id !== 'string' || next.projectId !== targetProjectId) {
            continue
          }

          if (!activeId || next.id === activeId) {
            setSession((prev) =>
              prev && prev.id === next.id
                ? { ...prev, ...next, lastSeq: Math.max(prev.lastSeq, next.lastSeq) }
                : next,
            )
          }
        }
      }
    },
    [replayAfterReconnect],
  )

  useRealtimeEvents(realtime, ['SessionEvent', 'SessionChanged'], project.id, handleRealtimeBatch)

  const modelAvailability = useMemo(
    () => evaluateModelAvailability(state.provider, state.model, providers),
    [state.provider, state.model, providers],
  )

  const promptGate = useMemo(
    () => evaluateCliPromptGate(session, events),
    [session, events],
  )

  const pendingApproval = useMemo(
    () => (session ? extractPendingApproval(session, events) : null),
    [session, events],
  )

  const streaming = Boolean(session && (session.status === 'running' || session.status === 'starting'))
  const displayTimeline = useMemo(() => {
    const timeline = buildChatTimeline(
      sanitizeSessionMessages(messages),
      sanitizeSessionEvents(events),
      streaming,
      {
        sessionId: session?.id,
        sessionMode: session?.mode,
      },
    )
    return buildDisplayTimeline(timeline)
  }, [messages, events, streaming, session?.id, session?.mode])

  const activeProviderStatus = providers.find((item) => item.kind === state.provider) ?? null
  const supportedModes = supportedApprovalModesFor(
    state.provider,
    approvalDefaults,
    activeProviderStatus?.supportedApprovalModes,
  )
  const readOnlyLocked = supportedModes.length === 1 && supportedModes[0] === 'readOnly'
  const effectiveApprovalMode: ApprovalMode = readOnlyLocked ? 'readOnly' : state.approvalMode
  const supportsFullAccess = supportedModes.includes('fullAccess')

  const filteredSlashCommands = useMemo(
    () => (slashMatch ? filterSlashCommands(slashCommands, slashMatch[1] ?? '') : []),
    [slashMatch, slashCommands],
  )
  const slashMenuOpen = Boolean(slashMatch && dismissedSlashText !== state.draft && filteredSlashCommands.length > 0)
  const safeSlashIndex = filteredSlashCommands.length > 0 ? Math.min(slashIndex, filteredSlashCommands.length - 1) : 0
  const activeSlashCommand = slashMenuOpen ? (filteredSlashCommands[safeSlashIndex] ?? null) : null

  const setView = useCallback(
    (view: ProjectChatView) => {
      updateState((prev) => ({ ...prev, view }))
    },
    [updateState],
  )

  const syncSelection = () => {
    const el = textareaRef.current

    if (!el) {
      return
    }

    const start = el.selectionStart ?? el.value.length
    const end = el.selectionEnd ?? start
    restoreSelectionRef.current = { start, end }
    updateState((prev) => {
      if (prev.selectionStart === start && prev.selectionEnd === end) {
        return prev
      }

      return { ...prev, selectionStart: start, selectionEnd: end }
    })
  }

  const handleAgentChange = async (next: ProjectAgentSelection) => {
    const cursor = restoreSelectionRef.current ?? { start: state.selectionStart, end: state.selectionEnd }
    const nextProviderStatus = providers.find((item) => item.kind === next.provider) ?? null
    const nextSupported = supportedApprovalModesFor(
      next.provider,
      approvalDefaults,
      nextProviderStatus?.supportedApprovalModes,
    )
    const keepApproval = nextSupported.includes(state.approvalMode)
      ? state.approvalMode
      : nextSupported[0] ?? 'ask'

    updateState((prev) => ({
      ...prev,
      provider: next.provider,
      model: next.model,
      effort: next.effort,
      approvalMode: keepApproval,
      selectionStart: cursor.start,
      selectionEnd: cursor.end,
    }))
    setErrorMessage(null)

    if (session && isActive(session.status) && session.provider === next.provider) {
      try {
        const updated = await updateProjectSessionSettings(project.id, session.id, {
          model: next.model,
          effort: next.effort,
        })
        setSession(updated)
      } catch (error: unknown) {
        setErrorMessage(apiErrorMessage(error, 'Could not update session model settings.'))
      }
    }

    restoreTextareaFocus(cursor)
  }

  const applyApprovalMode = async (mode: ApprovalMode, confirmFullAccess = false) => {
    updateState((prev) => ({ ...prev, approvalMode: mode }))

    if (session && isActive(session.status)) {
      try {
        const updated = await updateProjectSessionApprovalMode(project.id, session.id, mode, confirmFullAccess)
        setSession(updated)
      } catch (error: unknown) {
        setErrorMessage(apiErrorMessage(error, 'Could not update permission mode.'))
      }
    }
  }

  const handleApprovalSelect = (mode: ApprovalMode) => {
    if (mode === 'fullAccess') {
      setPendingFullAccess(true)
      setFullAccessConfirmOpen(true)
      return
    }

    void applyApprovalMode(mode, false)
  }

  const handleInsertFileReference = (filePath: string) => {
    const start = restoreSelectionRef.current?.start ?? state.selectionStart
    const end = restoreSelectionRef.current?.end ?? state.selectionEnd
    const inserted = insertTextAtSelection(state.draft, start, end, `@${filePath}`)
    restoreSelectionRef.current = { start: inserted.cursor, end: inserted.cursor }
    updateState((prev) => ({
      ...prev,
      draft: inserted.text,
      selectionStart: inserted.cursor,
      selectionEnd: inserted.cursor,
    }))
    setFileMenuOpen(false)
    restoreTextareaFocus({ start: inserted.cursor, end: inserted.cursor })
  }

  const handleInsertTranscript = useCallback(
    (snippet: string, expectedSessionId?: string | null) => {
      if (expectedSessionId !== undefined && activeSessionId !== expectedSessionId) {
        return
      }

      updateState((prev) => {
        const inserted = insertTextAtSelection(prev.draft, prev.selectionStart, prev.selectionEnd, snippet)
        return {
          ...prev,
          draft: inserted.text,
          selectionStart: inserted.cursor,
          selectionEnd: inserted.cursor,
        }
      })
      setTranscriptInsertSeq((seq) => seq + 1)
    },
    [activeSessionId, updateState],
  )

  const runSlashAppAction = (action: SlashCommandAppAction) => {
    if (action === 'model') {
      setAgentPickerOpen(true)
      return
    }

    if (action === 'permissions' && !readOnlyLocked) {
      setPermissionOpen(true)
      return
    }

    if (action === 'clear') {
      handleStartNewChat()
    }
  }

  const handlePickSlashCommand = (command: SlashCommand, mode: 'pick' | 'insert') => {
    if (mode === 'insert') {
      const next = `/${command.name} `
      restoreSelectionRef.current = { start: next.length, end: next.length }
      updateState((prev) => ({ ...prev, draft: next, selectionStart: next.length, selectionEnd: next.length }))
      setDismissedSlashText(next)
      restoreTextareaFocus({ start: next.length, end: next.length })
      return
    }

    if (command.action === 'app' && command.appAction) {
      setDismissedSlashText(state.draft)
      runSlashAppAction(command.appAction)
      return
    }

    if (command.action === 'terminal') {
      setView('terminal')
      return
    }

    const next = `/${command.name} `
    restoreSelectionRef.current = { start: next.length, end: next.length }
    updateState((prev) => ({ ...prev, draft: next, selectionStart: next.length, selectionEnd: next.length }))
    setDismissedSlashText(next)
    restoreTextareaFocus({ start: next.length, end: next.length })
  }

  const handleStartNewChat = () => {
    setSession(null)
    sessionRef.current = null
    setMessages([])
    setEvents([])
    eventsRef.current = []
    setErrorMessage(null)
    setStatusNotice(null)
    updateState((prev) => ({ ...prev, sessionId: null, view: 'chat' }))
    restoreTextareaFocus()
  }

  const handleResolveApproval = async (sessionId: string, requestId: string, choice: ApprovalChoice) => {
    setApprovalBusyId(requestId)
    setErrorMessage(null)
    try {
      const updated = await resolveProjectApproval(project.id, sessionId, requestId, choice)
      setSession(updated)
    } catch (error: unknown) {
      setErrorMessage(apiErrorMessage(error, 'Could not answer approval request.'))
    } finally {
      setApprovalBusyId(null)
    }
  }

  const submitMessage = async () => {
    const trimmed = state.draft.trim()

    if (!trimmed || busy || submittingRef.current || isMicRecording || slotMicRecording) {
      return
    }

    // CLI-02: Never silently substitute a missing saved model.
    if (modelAvailability.missing) {
      setStatusNotice('Select an available model before sending.')
      return
    }

    // CHAT-02 / D42: Never send text while the CLI is blocked on a trust, question, or permission dialog.
    if (promptGate.blocked) {
      setStatusNotice('Waiting for the CLI prompt before sending.')
      return
    }

    submittingRef.current = true
    setBusy(true)
    setErrorMessage(null)
    setStatusNotice(null)

    const targetProjectId = project.id
    const currentSession = sessionRef.current
    const canReuseSession = Boolean(currentSession && (isActive(currentSession.status) || currentSession.status === 'interrupted'))

    try {
      let nextSession: Session

      if (canReuseSession && currentSession) {
        nextSession = await sendProjectSessionMessage(targetProjectId, currentSession.id, {
          text: trimmed,
          delivery: 'queue',
          approvalMode: effectiveApprovalMode,
        })
      } else {
        nextSession = await startProjectSession(targetProjectId, {
          provider: state.provider,
          mode: effectiveApprovalMode === 'readOnly' ? 'ask' : 'write',
          text: trimmed,
          model: state.model,
          effort: state.effort,
          approvalMode: effectiveApprovalMode,
        })
      }

      if (activeProjectIdRef.current !== targetProjectId) {
        return
      }

      setSession(nextSession)
      sessionRef.current = nextSession
      restoreSelectionRef.current = { start: 0, end: 0 }
      updateState((prev) => ({
        ...prev,
        sessionId: nextSession.id,
        draft: '',
        selectionStart: 0,
        selectionEnd: 0,
      }))
    } catch (error: unknown) {
      if (activeProjectIdRef.current === targetProjectId) {
        setErrorMessage(apiErrorMessage(error, 'Could not send message.'))
      }
    } finally {
      submittingRef.current = false
      setBusy(false)
    }
  }

  const handleKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    const imeComposing =
      composingRef.current ||
      event.nativeEvent.isComposing ||
      event.key === 'Process' ||
      event.keyCode === 229

    if (imeComposing) {
      return
    }

    if (slashMenuOpen && activeSlashCommand) {
      if (event.key === 'ArrowDown') {
        event.preventDefault()
        setSlashIndex((prev) => (prev + 1) % filteredSlashCommands.length)
        return
      }

      if (event.key === 'ArrowUp') {
        event.preventDefault()
        setSlashIndex((prev) => (prev - 1 + filteredSlashCommands.length) % filteredSlashCommands.length)
        return
      }

      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        setDismissedSlashText(state.draft)
        return
      }

      if (event.key === 'Tab') {
        event.preventDefault()
        handlePickSlashCommand(activeSlashCommand, 'insert')
        return
      }

      if (event.key === 'Enter' && !event.shiftKey) {
        event.preventDefault()
        handlePickSlashCommand(activeSlashCommand, 'pick')
        return
      }
    }

    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault()
      if (isMicRecording || slotMicRecording) {
        return
      }

      void submitMessage()
    }
  }

  const handleStop = () => {
    if (!session) {
      return
    }

    void interruptProjectSession(project.id, session.id).catch(() => undefined)
  }

  if (state.view === 'terminal') {
    return (
      <div className="project-chat-root">
        <Suspense fallback={<LoadingState label="Loading terminal…" />}>
          <ProjectChatTerminalPane
            project={project}
            session={session}
            provider={state.provider}
            realtime={realtime}
            onBackToChat={() => setView('chat')}
            onOpenExternalTerminal={onOpenTerminal}
          />
        </Suspense>
      </div>
    )
  }

  const hasTranscript = displayTimeline.length > 0 || session?.status === 'interrupted' || promptGate.blocked

  return (
    <div className="project-chat-root">
      {hasTranscript && (
        <div className="project-chat-stream px-4 pt-6 pb-4">
          <div className="mx-auto flex w-full max-w-[660px] flex-col gap-4">
            {displayTimeline.map((entry) => (
              <TranscriptEntry key={entry.id} entry={entry} />
            ))}

            {session?.status === 'interrupted' && (
              <div
                role="status"
                className="flex flex-wrap items-center justify-between gap-3 rounded-card border border-warning/40 bg-card px-3.5 py-2.5 text-ui"
              >
                <div className="flex min-w-0 items-start gap-2">
                  <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
                  <div className="flex min-w-0 flex-col gap-0.5">
                    <span className="font-medium text-foreground">Interrupted</span>
                    {session.statusDetail && (
                      <span className="text-meta text-muted-foreground">{session.statusDetail}</span>
                    )}
                  </div>
                </div>
                <div className="flex shrink-0 items-center gap-2">
                  <Button
                    variant="secondary"
                    onClick={() => restoreTextareaFocus()}
                  >
                    <RotateCcw aria-hidden="true" className="size-3.5" />
                    Resume
                  </Button>
                  <Button
                    variant="secondary"
                    onClick={handleStartNewChat}
                  >
                    <MessageSquarePlus aria-hidden="true" className="size-3.5" />
                    Start new chat
                  </Button>
                </div>
              </div>
            )}

            {promptGate.blocked && promptGate.reason === 'terminal_dialog' && (
              <div
                role="status"
                className="flex flex-wrap items-center justify-between gap-3 rounded-card border border-warning/40 bg-card px-3.5 py-2.5 text-ui"
              >
                <div className="flex min-w-0 items-start gap-2">
                  <Hand aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
                  <div className="flex min-w-0 flex-col gap-0.5">
                    <span className="font-medium text-foreground">
                      {promptGate.detail ?? 'The CLI asks something in the terminal'}
                    </span>
                  </div>
                </div>
                <Button variant="primary" onClick={() => setView('terminal')}>
                  <Terminal aria-hidden="true" className="size-3.5" />
                  Answer in terminal
                </Button>
              </div>
            )}

            {promptGate.blocked && promptGate.reason === 'approval' && pendingApproval && session && (
              <ApprovalCard
                sessionId={session.id}
                approval={pendingApproval}
                busy={approvalBusyId === pendingApproval.requestId}
                onDecide={handleResolveApproval}
              />
            )}
          </div>
        </div>
      )}

      <div className={`flex flex-col px-4 ${hasTranscript ? 'pb-5 pt-2' : 'flex-1 justify-center py-8'}`}>
        <div className="project-chat-composer-shell">
          {modelAvailability.missing && (
            <div
              role="status"
              className="flex items-center gap-2 rounded-control border border-warning/40 bg-tint-amber px-3 py-2 text-meta text-foreground"
            >
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
              <span>
                Saved model {modelAvailability.savedModel} is no longer available. Select an available model to continue.
              </span>
            </div>
          )}

          {statusNotice && (
            <p role="status" className="px-1 text-meta text-muted-foreground">
              {statusNotice}
            </p>
          )}

          {errorMessage && (
            <div role="alert" className="flex items-center gap-2 rounded-control border border-danger/40 bg-card px-3 py-2 text-meta text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{errorMessage}</span>
            </div>
          )}

          <div data-testid="project-chat-composer" className="project-chat-composer">
            {slashMenuOpen && (
              <SlashCommandMenu
                listboxId={slashListboxId}
                optionIdPrefix={slashOptionPrefix}
                provider={state.provider}
                commands={filteredSlashCommands}
                activeIndex={safeSlashIndex}
                onHighlight={setSlashIndex}
                onSelect={(command) => handlePickSlashCommand(command, 'pick')}
              />
            )}

            {fileMenuOpen && (
              <Suspense fallback={null}>
                <ProjectFileMentionMenu
                  projectId={project.id}
                  onSelect={handleInsertFileReference}
                  onClose={() => {
                    setFileMenuOpen(false)
                    restoreTextareaFocus()
                  }}
                />
              </Suspense>
            )}

            <textarea
              ref={textareaRef}
              rows={2}
              aria-label="Message agent"
              placeholder={composerPlaceholder}
              role={slashMenuOpen ? 'combobox' : undefined}
              aria-autocomplete={slashMenuOpen ? 'list' : undefined}
              aria-expanded={slashMenuOpen ? true : undefined}
              aria-controls={slashMenuOpen ? slashListboxId : undefined}
              aria-activedescendant={
                slashMenuOpen && activeSlashCommand ? `${slashOptionPrefix}-${safeSlashIndex}` : undefined
              }
              value={state.draft}
              onCompositionStart={() => {
                composingRef.current = true
              }}
              onCompositionEnd={() => {
                composingRef.current = false
              }}
              onChange={(event) => {
                const value = event.target.value
                const start = event.target.selectionStart ?? value.length
                const end = event.target.selectionEnd ?? start
                restoreSelectionRef.current = { start, end }
                setDismissedSlashText(null)
                setSlashIndex(0)
                updateState((prev) => ({
                  ...prev,
                  draft: value,
                  selectionStart: start,
                  selectionEnd: end,
                }))
              }}
              onSelect={syncSelection}
              onKeyUp={syncSelection}
              onMouseUp={syncSelection}
              onKeyDown={handleKeyDown}
              className="project-chat-textarea text-body"
            />

            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex min-w-0 flex-wrap items-center gap-1">
                <div ref={contextMenuRef} className="relative inline-flex items-center">
                  <button
                    type="button"
                    aria-label="Add context"
                    aria-haspopup="menu"
                    aria-expanded={contextMenuOpen}
                    onClick={() => {
                      void ProjectFileMentionMenu.preload()
                      setContextMenuOpen((prev) => !prev)
                    }}
                    className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground"
                  >
                    <Plus aria-hidden="true" className="size-4" />
                  </button>

                  {contextMenuOpen && (
                    <div
                      role="menu"
                      aria-label="Context options"
                      className="project-chat-popover w-[220px] p-1"
                    >
                      <button
                        type="button"
                        role="menuitem"
                        onClick={() => {
                          setContextMenuOpen(false)
                          setFileMenuOpen(true)
                        }}
                        className="flex w-full cursor-pointer items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-ui text-foreground transition-colors duration-150 hover:bg-shell-hover"
                      >
                        <FileCode aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                        <span>File reference</span>
                      </button>
                    </div>
                  )}
                </div>

                <ProjectAgentPicker
                  provider={state.provider}
                  providers={providers}
                  model={state.model}
                  effort={state.effort}
                  open={agentPickerOpen}
                  onOpenChange={setAgentPickerOpen}
                  onChange={(next) => void handleAgentChange(next)}
                  onRestoreFocus={() => restoreTextareaFocus()}
                />

                <PermissionModePopover
                  mode={effectiveApprovalMode}
                  readOnlyLocked={readOnlyLocked}
                  readOnlyReason="This CLI only supports read-only mode."
                  supportsFullAccess={supportsFullAccess}
                  open={permissionOpen}
                  onOpenChange={setPermissionOpen}
                  onSelect={handleApprovalSelect}
                />
              </div>

              <div className="ml-auto flex shrink-0 items-center gap-1">
                {streaming && (
                  <button
                    type="button"
                    aria-label="Stop response"
                    onClick={handleStop}
                    className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md border border-shell-divider bg-card text-foreground transition-colors duration-150 hover:bg-shell-hover"
                  >
                    <Square aria-hidden="true" className="size-3 fill-current" />
                  </button>
                )}

                <button
                  type="button"
                  aria-label="Terminal"
                  onClick={() => setView('terminal')}
                  className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground"
                >
                  <Terminal aria-hidden="true" className="size-3.5" />
                </button>

                {renderMicControl?.({
                  disabled: busy,
                  projectId: project.id,
                  sessionId: activeSessionId,
                  onInsertTranscript: handleInsertTranscript,
                  onRecordingChange: setSlotMicRecording,
                })}
              </div>
            </div>
          </div>

          <ProjectFolderMenu
            project={project}
            projects={projects}
            environments={environments}
            selectedEnvironmentId={selectedEnvironmentId}
            onSelectProject={onSelectProject}
            onAddProject={onAddProject}
            onSelectEnvironment={onSelectEnvironment}
          />
        </div>
      </div>

      <FullAccessConfirmDialog
        open={fullAccessConfirmOpen}
        projectName={project.name}
        busy={busy}
        onCancel={() => {
          setFullAccessConfirmOpen(false)
          setPendingFullAccess(false)
        }}
        onConfirm={() => {
          if (pendingFullAccess) {
            setFullAccessConfirmOpen(false)
            setPendingFullAccess(false)
            void applyApprovalMode('fullAccess', true)
          }
        }}
      />
    </div>
  )
}
