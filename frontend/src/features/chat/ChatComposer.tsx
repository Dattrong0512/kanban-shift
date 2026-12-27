import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode, type RefObject } from 'react'
import {
  ArrowRightLeft,
  ArrowUp,
  BarChart3,
  Check,
  Clock,
  Code2,
  FileDiff,
  FileText,
  GitBranch,
  MessageSquare,
  Plus,
  Square,
  Terminal,
  X,
} from 'lucide-react'
import type { AgentTokenUsage } from '../agents/agentApi'
import { supportedApprovalModesFor, type ApprovalMode, type ProjectApprovalModes } from '../agents/approvals'
import type { TicketDiffStats } from '../git/gitApi'
import type { ProviderKind, ProviderStatus } from '../providers/providerApi'
import { formatCompactTokens, formatUsd } from '../usage/usageApi'
import type { AgentChoice } from '../workflow/workflowApi'
import type {
  ChatIntent,
  QueuedFollowUpMessage,
  SlashCommand,
  SlashCommandAppAction,
} from './chatApi'
import { ModelEffortPopover } from './ModelEffortPopover'
import { PermissionModePopover } from './PermissionModePopover'
import { SlashCommandMenu } from './SlashCommandMenu'

export interface SessionStatsSlotProps {
  ticketId: string
  sessionId: string | null
  fallbackTokenUsage: AgentTokenUsage | null
  contextPercent: number | null
}

export interface ChatComposerProps {
  ticketId: string
  sessionId: string | null
  provider: ProviderKind
  providers: readonly ProviderStatus[]
  approvalDefaults?: ProjectApprovalModes | null
  model: string | null
  effort: string | null
  /** Pending Lead change for the next turn while a turn or step is currently running. */
  pendingNext?: AgentChoice | null
  /** Provider whose slash commands are shown when typing `/` (follows the Lead selection). */
  slashCommandProvider?: ProviderKind
  slashCommands?: readonly SlashCommand[]
  onOpenSlashCommands?: () => void
  approvalMode: ApprovalMode
  planning?: boolean
  /** The running workflow step that gets the next message. */
  messageStep?: string | null
  /** A workflow step writes, so an edit waits for the choice of the user. */
  workflowWrites?: boolean
  intent: ChatIntent
  diffStats: TicketDiffStats
  tokenUsage: AgentTokenUsage | null
  contextPercent: number | null
  streaming: boolean
  busy: boolean
  disabled?: boolean
  disabledHint?: string | null
  canInsertBrief?: boolean
  hasActiveTerminal?: boolean
  queuedMessages?: readonly QueuedFollowUpMessage[]
  draftValue?: string
  containerRef?: RefObject<HTMLDivElement | null>
  onDraftChange?: (text: string) => void
  onSend: (text: string) => void | boolean | Promise<void | boolean>
  onStop?: () => void
  onCancelQueuedMessage?: (messageId: string) => void
  onIntentChange: (intent: ChatIntent) => void
  onInsertTicketBrief?: () => void
  onContinueFromTerminal?: () => void
  onModelEffortChange: (next: { provider: ProviderKind; model: string; effort: string }) => void
  onApprovalModeChange: (mode: ApprovalMode) => void
  onFocusChanges: () => void
  onFocusTerminal: () => void
  onSlashAppAction?: (action: SlashCommandAppAction) => void
  onSlashTerminalCommand?: (command: SlashCommand) => void
  /** Optional integration slot allowing `SessionStatsTrigger` to plug in seamlessly. */
  renderStatsTrigger?: (props: SessionStatsSlotProps) => ReactNode
}

const INTENT_OPTIONS: ReadonlyArray<{
  id: ChatIntent
  label: string
  description: string
  icon: typeof MessageSquare
}> = [
  {
    id: 'ask',
    label: 'Ask',
    description: 'Read-only Q&A — never edits files or workflow state.',
    icon: MessageSquare,
  },
  {
    id: 'changeCode',
    label: 'Change code',
    description: 'Chat and apply edits in this ticket workspace.',
    icon: Code2,
  },
  {
    id: 'changeScope',
    label: 'Change scope',
    description: 'Move back to Plan to revise acceptance criteria and approach.',
    icon: GitBranch,
  },
]

function filterSlashCommands(commands: readonly SlashCommand[], query: string): SlashCommand[] {
  const q = query.trim().toLowerCase()

  if (!q) {
    return [...commands]
  }

  const prefix: SlashCommand[] = []
  const nameContains: SlashCommand[] = []

  for (const cmd of commands) {
    const nameLower = cmd.name.toLowerCase()

    if (nameLower.startsWith(q)) {
      prefix.push(cmd)
    } else if (nameLower.includes(q)) {
      nameContains.push(cmd)
    }
  }

  return [...prefix, ...nameContains]
}

function computeCacheHitPercent(usage: AgentTokenUsage | null): number | null {
  if (!usage) {
    return null
  }

  const cacheRead =
    typeof usage.cacheReadInputTokens === 'number' && Number.isFinite(usage.cacheReadInputTokens)
      ? usage.cacheReadInputTokens
      : 0
  const input =
    typeof usage.inputTokens === 'number' && Number.isFinite(usage.inputTokens) ? usage.inputTokens : 0
  const cacheWrite =
    typeof usage.cacheCreationInputTokens === 'number' && Number.isFinite(usage.cacheCreationInputTokens)
      ? usage.cacheCreationInputTokens
      : 0
  const denominator = input + cacheRead + cacheWrite

  if (cacheRead <= 0 || denominator <= 0) {
    return null
  }

  return Math.round((cacheRead / denominator) * 1000) / 10
}

function DefaultCompactStatsPill({
  tokenUsage,
  contextPercent,
}: {
  tokenUsage: AgentTokenUsage | null
  contextPercent: number | null
}) {
  const [open, setOpen] = useState(false)
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    const onKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [open])

  const totalTokens =
    typeof tokenUsage?.totalTokens === 'number' && Number.isFinite(tokenUsage.totalTokens) && tokenUsage.totalTokens > 0
      ? tokenUsage.totalTokens
      : null
  const roundedCtx =
    typeof contextPercent === 'number' && Number.isFinite(contextPercent)
      ? Math.max(0, Math.min(100, Math.round(contextPercent)))
      : null

  if (totalTokens === null && roundedCtx === null) {
    return null
  }

  const cacheHit = computeCacheHitPercent(tokenUsage)
  const summaryParts = [
    totalTokens !== null ? formatCompactTokens(totalTokens) : null,
    roundedCtx !== null ? `${roundedCtx}%` : null,
  ].filter((part): part is string => part !== null)

  return (
    <div ref={containerRef} className="relative">
      <button
        ref={triggerRef}
        type="button"
        data-testid="session-stats-trigger"
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-label={`Session statistics: ${summaryParts.join(' · ')}`}
        onClick={() => setOpen((prev) => !prev)}
        className="inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-md px-1.5 font-mono text-code tabular-nums text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
      >
        <BarChart3 aria-hidden="true" className="size-3 shrink-0" />
        <span>{summaryParts.join(' · ')}</span>
      </button>

      {open && (
        <div
          role="dialog"
          aria-label="Session statistics"
          className="absolute right-0 bottom-full z-40 mb-2 w-[264px] max-w-[calc(100vw-24px)] rounded-lg border border-border bg-card p-3.5 text-meta shadow-card-drag"
        >
          <p className="mb-2 text-ui font-semibold text-foreground">Session statistics</p>
          <dl className="m-0 flex flex-col gap-1.5">
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Total tokens</dt>
              <dd className="m-0 font-mono tabular-nums text-foreground">
                {totalTokens !== null ? formatCompactTokens(totalTokens) : '—'}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Input / Output</dt>
              <dd className="m-0 font-mono tabular-nums text-foreground">
                {typeof tokenUsage?.inputTokens === 'number' ? formatCompactTokens(tokenUsage.inputTokens) : '—'}
                {' / '}
                {typeof tokenUsage?.outputTokens === 'number' ? formatCompactTokens(tokenUsage.outputTokens) : '—'}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Cache hit</dt>
              <dd className="m-0 font-mono tabular-nums text-foreground">
                {cacheHit !== null ? `${cacheHit.toFixed(1)}%` : '—'}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Context</dt>
              <dd className="m-0 font-mono tabular-nums text-foreground">
                {roundedCtx !== null ? `${roundedCtx}%` : '—'}
              </dd>
            </div>
            <div className="flex items-center justify-between gap-3">
              <dt className="text-muted-foreground">Reported cost</dt>
              <dd className="m-0 font-mono tabular-nums text-foreground">
                {formatUsd(typeof tokenUsage?.reportedCostUsd === 'number' ? tokenUsage.reportedCostUsd : null)}
              </dd>
            </div>
          </dl>
        </div>
      )}
    </div>
  )
}

/** One rounded card for the message with its `+` menu, model, permissions, context and send button. The changed files and Open in CLI are in a quiet row below. */
export function ChatComposer({
  ticketId,
  sessionId,
  provider,
  providers,
  approvalDefaults = null,
  model,
  effort,
  pendingNext = null,
  slashCommandProvider,
  slashCommands = [],
  onOpenSlashCommands,
  approvalMode,
  planning,
  messageStep = null,
  workflowWrites = false,
  intent,
  diffStats,
  tokenUsage,
  contextPercent,
  streaming,
  busy,
  disabled = false,
  disabledHint = null,
  canInsertBrief = false,
  hasActiveTerminal = false,
  queuedMessages = [],
  draftValue,
  containerRef,
  onDraftChange,
  onSend,
  onStop,
  onCancelQueuedMessage,
  onIntentChange,
  onInsertTicketBrief,
  onContinueFromTerminal,
  onModelEffortChange,
  onApprovalModeChange,
  onFocusChanges,
  onFocusTerminal,
  onSlashAppAction,
  onSlashTerminalCommand,
  renderStatsTrigger,
}: ChatComposerProps) {
  const [internalText, setInternalText] = useState('')
  const [menuOpen, setMenuOpen] = useState(false)
  const [modelPopoverOpen, setModelPopoverOpen] = useState(false)
  const [permissionPopoverOpen, setPermissionPopoverOpen] = useState(false)
  const [slashIndex, setSlashIndex] = useState(0)
  const [dismissedSlashText, setDismissedSlashText] = useState<string | null>(null)
  const slashListboxId = useId()
  const slashOptionPrefix = useId()
  const menuContainerRef = useRef<HTMLDivElement>(null)
  const menuTriggerRef = useRef<HTMLButtonElement>(null)
  const cardRef = useRef<HTMLDivElement>(null)
  const textareaRef = useRef<HTMLTextAreaElement>(null)
  const activeTicketIdRef = useRef(ticketId)
  const composingRef = useRef(false)
  const submittingRef = useRef(false)

  useEffect(() => {
    activeTicketIdRef.current = ticketId
  }, [ticketId])

  const text = draftValue !== undefined ? draftValue : internalText

  const setText = (next: string) => {
    setDismissedSlashText(null)
    setSlashIndex(0)

    if (onDraftChange) {
      onDraftChange(next)
    } else {
      setInternalText(next)
    }
  }

  useEffect(() => {
    const el = textareaRef.current

    if (!el) {
      return
    }

    el.style.height = 'auto'
    el.style.height = `${Math.min(el.scrollHeight, 180)}px`
  }, [text])

  useEffect(() => {
    if (!menuOpen) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (menuContainerRef.current && !menuContainerRef.current.contains(event.target as Node)) {
        setMenuOpen(false)
      }
    }

    const onKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        setMenuOpen(false)
        menuTriggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [menuOpen])

  const activeProviderStatus = providers.find((item) => item.kind === provider) ?? null
  const supportedApprovalModes = supportedApprovalModesFor(
    provider,
    approvalDefaults,
    activeProviderStatus?.supportedApprovalModes,
  )
  const providerReadOnlyOnly =
    supportedApprovalModes.length === 1 && supportedApprovalModes[0] === 'readOnly'
  const permissionReadOnlyLocked = intent === 'ask' || providerReadOnlyOnly
  const supportsFullAccess = supportedApprovalModes.includes('fullAccess')

  const slashMatch = !disabled ? /^\/([^\s]*)$/.exec(text) : null
  const typingSlashCommand = Boolean(slashMatch)
  useEffect(() => {
    if (typingSlashCommand) onOpenSlashCommands?.()
  }, [typingSlashCommand, onOpenSlashCommands])
  const filteredSlashCommands = useMemo(
    () => (slashMatch ? filterSlashCommands(slashCommands, slashMatch[1] ?? '') : []),
    [slashMatch, slashCommands],
  )
  const slashMenuOpen = Boolean(
    slashMatch &&
      dismissedSlashText !== text &&
      filteredSlashCommands.length > 0,
  )
  const safeSlashIndex =
    filteredSlashCommands.length > 0 ? Math.min(slashIndex, filteredSlashCommands.length - 1) : 0
  const activeSlashCommand = slashMenuOpen ? (filteredSlashCommands[safeSlashIndex] ?? null) : null
  const effectiveSlashProvider = slashCommandProvider ?? provider

  const openStatsPopover = () => {
    const trigger = cardRef.current?.querySelector<HTMLButtonElement>(
      '[data-testid="session-stats-trigger"], button[aria-label^="Session statistics"]',
    )

    if (!trigger) {
      return
    }

    if (trigger.getAttribute('aria-expanded') !== 'true') {
      trigger.click()
    }

    trigger.focus()
  }

  const runAppAction = (action: SlashCommandAppAction) => {
    if (action === 'model') {
      setModelPopoverOpen(true)
      return
    }

    if (action === 'permissions') {
      if (!permissionReadOnlyLocked) {
        setPermissionPopoverOpen(true)
      }

      return
    }

    if (action === 'stats') {
      openStatsPopover()
      return
    }

    if (action === 'diff') {
      onFocusChanges()
      return
    }

    onSlashAppAction?.(action)
  }

  const skillPrompt = (command: SlashCommand) =>
    `Use the KanbanShift skill "${command.name.slice('skill:'.length)}". Read it with kanbanshift_get_skill before working on this request.`

  const executeSlashCommand = (command: SlashCommand, mode: 'pick' | 'insert') => {
    if (command.action === 'applySkill') {
      setText(`${skillPrompt(command)}\n\n`)
      textareaRef.current?.focus()
      return
    }

    if (mode === 'insert') {
      const inserted = `/${command.name}${command.argumentHint || command.action === 'send' ? ' ' : ''}`
      setText(inserted)
      setDismissedSlashText(inserted)
      textareaRef.current?.focus()
      return
    }

    if (command.action === 'app' && command.appAction) {
      setText('')
      runAppAction(command.appAction)
      return
    }

    if (command.action === 'terminal') {
      setText('')
      if (onSlashTerminalCommand) {
        onSlashTerminalCommand(command)
      } else {
        onFocusTerminal()
      }

      return
    }

    // For `send` commands: insert into the composer so the user can add arguments or press Enter to send.
    const exactTyped = text.trim().toLowerCase() === `/${command.name.toLowerCase()}`

    if (exactTyped && !command.argumentHint) {
      sendRawText(text.trim())
      return
    }

    const inserted = `/${command.name} `
    setText(inserted)
    setDismissedSlashText(inserted)
    textareaRef.current?.focus()
  }

  const hasText = text.trim().length > 0

  const sendRawText = (trimmed: string) => {
    if (!trimmed || disabled || busy || submittingRef.current) {
      return
    }

    const submittedTicketId = ticketId
    const result = onSend(trimmed)

    if (result instanceof Promise) {
      submittingRef.current = true
      void result
        .then((accepted) => {
          if (accepted !== false && activeTicketIdRef.current === submittedTicketId) {
            setText('')
          }
        })
        .finally(() => {
          submittingRef.current = false
        })
      return
    }

    if (result !== false) {
      setText('')
    }
  }

  const submit = () => {
    const trimmed = text.trim()

    if (!trimmed || disabled || busy || submittingRef.current) {
      return
    }

    // Intercept exact app or terminal slash commands so terminal-only commands are never sent as chat text.
    const cmdMatch = /^\/([^\s]+)(?:\s+([\s\S]*))?$/.exec(trimmed)

    if (cmdMatch) {
      const token = (cmdMatch[1] ?? '').toLowerCase()
      const matched = slashCommands.find((item) => item.name.toLowerCase() === token)

      if (matched?.action === 'applySkill') {
        const task = cmdMatch[2]
        sendRawText(task ? `${skillPrompt(matched)}\n\n${task}` : skillPrompt(matched))
        return
      }

      if (matched && matched.action === 'app' && matched.appAction) {
        setText('')
        runAppAction(matched.appAction)
        return
      }

      if (matched && matched.action === 'terminal') {
        setText('')
        if (onSlashTerminalCommand) {
          onSlashTerminalCommand(matched)
        } else {
          onFocusTerminal()
        }

        return
      }
    }

    sendRawText(trimmed)
  }

  const handleKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    const isImeComposing =
      composingRef.current ||
      event.nativeEvent.isComposing ||
      event.key === 'Process' ||
      event.keyCode === 229

    if (isImeComposing) {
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
        setDismissedSlashText(text)
        return
      }

      if (event.key === 'Tab') {
        event.preventDefault()
        executeSlashCommand(activeSlashCommand, 'insert')
        return
      }

      if (event.key === 'Enter' && !event.shiftKey) {
        event.preventDefault()
        executeSlashCommand(activeSlashCommand, 'pick')
        return
      }
    }

    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault()
      submit()
    }
  }

  const placeholder =
    disabled && disabledHint
      ? disabledHint
      : messageStep
      ? `Message ${messageStep} while it runs...`
      : workflowWrites
      ? 'Ask for an edit. You choose when it runs...'
      : intent === 'ask'
        ? planning ? 'Ask about the plan (read-only)...' : 'Ask about this ticket (read-only)...'
        : intent === 'changeScope'
          ? 'Describe the scope change to re-plan...'
          : 'Continue working on this task...'

  const fileCountLabel = `${diffStats.filesChanged} ${diffStats.filesChanged === 1 ? 'file' : 'files'} changed`
  const nestedRepositories = diffStats.nestedRepositories ?? 0
  const nestedLabel = `${nestedRepositories} nested ${nestedRepositories === 1 ? 'repository' : 'repositories'} not included`
  const hasLineCounts = diffStats.linesAdded !== null || diffStats.linesRemoved !== null

  return (
    <div ref={containerRef} className="shrink-0 bg-background px-3 pt-2 pb-3.5 sm:px-5">
      <div className="mx-auto flex w-full max-w-[768px] flex-col gap-1.5">
        {/* Queued follow-up banner above composer */}
        {queuedMessages.length > 0 && (
          <div
            data-testid="queued-followup-banner"
            className="flex flex-col gap-1 rounded-md border border-border bg-surface px-3 py-1.5 text-meta"
          >
            {queuedMessages.map((item) => (
              <div key={item.id} className="flex items-center justify-between gap-2">
                <span className="flex min-w-0 items-center gap-1.5 text-muted-foreground">
                  <Clock aria-hidden="true" className="size-3 shrink-0 text-primary" />
                  <span className="shrink-0 font-medium text-foreground">Queued</span>
                  <span className="truncate">{item.text}</span>
                </span>
                {onCancelQueuedMessage && (
                  <button
                    type="button"
                    aria-label="Cancel queued message"
                    onClick={() => onCancelQueuedMessage(item.id)}
                    className="inline-flex h-6 shrink-0 cursor-pointer items-center gap-1 rounded-md px-2 text-meta font-medium text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
                  >
                    <X aria-hidden="true" className="size-3" />
                    <span>Cancel</span>
                  </button>
                )}
              </div>
            ))}
          </div>
        )}

        <div
          ref={cardRef}
          data-testid="chat-composer-card"
          className="relative flex flex-col overflow-visible rounded-dialog border border-border/80 bg-card shadow-composer transition-colors duration-150 focus-within:border-ring"
        >
          {slashMenuOpen && (
            <SlashCommandMenu
              listboxId={slashListboxId}
              optionIdPrefix={slashOptionPrefix}
              provider={effectiveSlashProvider}
              commands={filteredSlashCommands}
              activeIndex={safeSlashIndex}
              onHighlight={setSlashIndex}
              onSelect={(command) => executeSlashCommand(command, 'pick')}
            />
          )}

          <div className="flex flex-col gap-2 px-3.5 pt-3 pb-2.5">
            <label htmlFor={`chat-composer-${ticketId}`} className="sr-only">
              Message to agent
            </label>
            <textarea
              id={`chat-composer-${ticketId}`}
              ref={textareaRef}
              rows={1}
              value={text}
              disabled={disabled}
              role={slashMenuOpen ? 'combobox' : undefined}
              aria-autocomplete={slashMenuOpen ? 'list' : undefined}
              aria-expanded={slashMenuOpen ? true : undefined}
              aria-controls={slashMenuOpen ? slashListboxId : undefined}
              aria-activedescendant={
                slashMenuOpen && activeSlashCommand ? `${slashOptionPrefix}-${safeSlashIndex}` : undefined
              }
              onCompositionStart={() => {
                composingRef.current = true
              }}
              onCompositionEnd={() => {
                composingRef.current = false
              }}
              onChange={(e) => setText(e.target.value)}
              onKeyDown={handleKeyDown}
              placeholder={placeholder}
              className="max-h-[180px] min-h-[44px] w-full resize-none border-0 bg-transparent text-ui text-foreground placeholder:text-muted-foreground focus-visible:outline-none disabled:cursor-not-allowed disabled:opacity-60"
            />

            <div className="flex flex-wrap items-center justify-between gap-x-1.5 gap-y-1.5 pt-0.5">
              <div className="flex min-w-0 flex-wrap items-center gap-1">
                <div ref={menuContainerRef} className="relative shrink-0">
                  <button
                    ref={menuTriggerRef}
                    type="button"
                    aria-haspopup="menu"
                    aria-expanded={menuOpen}
                    aria-label="Prompt options and intent"
                    title="Insert ticket brief or switch intent"
                    onClick={() => setMenuOpen((prev) => !prev)}
                    className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
                  >
                    <Plus aria-hidden="true" className="size-4" />
                  </button>

                  {menuOpen && (
                    <div
                      role="menu"
                      aria-label="Composer options"
                      className="absolute bottom-full left-0 z-40 mb-2 w-[284px] max-w-[calc(100vw-32px)] rounded-lg border border-border bg-card p-1.5 shadow-card-drag"
                    >
                      {canInsertBrief && onInsertTicketBrief && (
                        <button
                          type="button"
                          role="menuitem"
                          onClick={() => {
                            setMenuOpen(false)
                            onInsertTicketBrief()
                            textareaRef.current?.focus()
                          }}
                          className="flex w-full cursor-pointer items-center gap-2 rounded-md px-2.5 py-2 text-left text-ui font-medium text-foreground transition-colors duration-150 hover:bg-muted"
                        >
                          <FileText aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
                          <span>Insert ticket brief</span>
                        </button>
                      )}

                      {hasActiveTerminal && onContinueFromTerminal && (
                        <button
                          type="button"
                          role="menuitem"
                          onClick={() => {
                            setMenuOpen(false)
                            onContinueFromTerminal()
                          }}
                          className="flex w-full cursor-pointer items-center gap-2 rounded-md px-2.5 py-2 text-left text-ui font-medium text-foreground transition-colors duration-150 hover:bg-muted"
                        >
                          <ArrowRightLeft aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
                          <span>Continue terminal in chat</span>
                        </button>
                      )}

                      <div className="my-1 border-t border-border" />
                      <p className="px-2.5 py-1 text-meta font-semibold text-muted-foreground">Intent mode</p>
                      {INTENT_OPTIONS.filter((opt) => !planning || opt.id !== 'changeCode').map((opt) => {
                        const Icon = opt.icon
                        const selected = intent === opt.id
                        return (
                          <button
                            key={opt.id}
                            type="button"
                            role="menuitemradio"
                            aria-checked={selected}
                            onClick={() => {
                              setMenuOpen(false)
                              onIntentChange(opt.id)
                              textareaRef.current?.focus()
                            }}
                            className={`flex w-full cursor-pointer items-start justify-between gap-2 rounded-md px-2.5 py-2 text-left transition-colors duration-150 hover:bg-muted ${
                              selected ? 'bg-muted' : ''
                            }`}
                          >
                            <span className="flex items-start gap-2">
                              <Icon aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-muted-foreground" />
                              <span className="flex flex-col">
                                <span className="text-ui font-medium text-foreground">{opt.label}</span>
                                <span className="text-meta leading-snug text-muted-foreground">{opt.description}</span>
                              </span>
                            </span>
                            {selected && <Check aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-primary" />}
                          </button>
                        )
                      })}
                    </div>
                  )}
                </div>

                {planning && intent === 'ask' ? (
                  <span className="text-meta text-muted-foreground">{messageStep ? `To ${messageStep}` : 'Ask · Read only'}</span>
                ) : (
                  intent !== 'changeCode' && (
                    <button
                      type="button"
                      onClick={() => onIntentChange(planning ? 'ask' : 'changeCode')}
                      title="Click to reset intent to Change code"
                      className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md bg-muted px-2 text-meta font-medium text-foreground transition-colors duration-150 hover:bg-border/60"
                    >
                      <span>{intent === 'ask' ? 'Ask' : 'Change scope'}</span>
                      <X aria-hidden="true" className="size-3 text-muted-foreground" />
                    </button>
                  )
                )}

                <ModelEffortPopover
                  provider={provider}
                  providers={providers}
                  model={model}
                  effort={effort}
                  pendingNext={pendingNext}
                  disabled={disabled}
                  open={modelPopoverOpen}
                  onOpenChange={setModelPopoverOpen}
                  onChange={onModelEffortChange}
                />

                <PermissionModePopover
                  mode={approvalMode}
                  readOnlyLocked={permissionReadOnlyLocked}
                  readOnlyReason={
                    intent === 'ask'
                      ? undefined
                      : 'This provider CLI only supports read-only mode.'
                  }
                  supportsFullAccess={supportsFullAccess}
                  disabled={disabled}
                  open={permissionPopoverOpen}
                  onOpenChange={setPermissionPopoverOpen}
                  onSelect={onApprovalModeChange}
                />

                {renderStatsTrigger ? (
                  renderStatsTrigger({
                    ticketId,
                    sessionId,
                    fallbackTokenUsage: tokenUsage,
                    contextPercent,
                  })
                ) : (
                  <DefaultCompactStatsPill tokenUsage={tokenUsage} contextPercent={contextPercent} />
                )}
              </div>

              <div className="ml-auto flex shrink-0 items-center gap-1.5">
                {streaming && onStop && (
                  <button
                    type="button"
                    onClick={onStop}
                    aria-label="Stop response"
                    title="Stop response"
                    className="inline-flex size-8 cursor-pointer items-center justify-center rounded-md border border-border bg-card text-foreground transition-colors duration-150 hover:bg-muted"
                  >
                    <Square aria-hidden="true" className="size-3 fill-current" />
                  </button>
                )}

                {(!streaming || hasText) && (
                  <button
                    type="button"
                    disabled={disabled || busy || !hasText}
                    onClick={submit}
                    aria-label="Send message"
                    title={streaming || messageStep ? 'Send now (Enter). The agent reads it right away.' : 'Send message (Enter)'}
                    className="inline-flex size-8 cursor-pointer items-center justify-center brand-action rounded-md bg-primary text-primary-foreground transition-opacity duration-150 hover:opacity-90 disabled:cursor-not-allowed disabled:opacity-40"
                  >
                    <ArrowUp aria-hidden="true" className="size-4" />
                  </button>
                )}
              </div>
            </div>
          </div>
        </div>

        {/* What the workspace looks like now */}
        <div className="flex items-center justify-between gap-2 px-2">
          <button
            type="button"
            onClick={onFocusChanges}
            aria-label={
              diffStats.filesChanged > 0
                ? `View ${diffStats.filesChanged} ${diffStats.filesChanged === 1 ? 'file' : 'files'} changed`
                : 'View workspace changes'
            }
            className="inline-flex h-6 min-w-0 cursor-pointer items-center gap-1.5 rounded-md px-1 text-meta text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
          >
            <FileDiff aria-hidden="true" className="size-3.5 shrink-0" />
            <span className={`truncate ${diffStats.filesChanged > 0 ? 'font-medium text-foreground' : ''}`}>
              {diffStats.filesChanged > 0 ? fileCountLabel : 'No changes'}
            </span>
            {diffStats.filesChanged > 0 && hasLineCounts && (
              <span className="inline-flex shrink-0 items-center gap-1 font-mono tabular-nums">
                <span className="text-success">+{diffStats.linesAdded ?? 0}</span>
                <span className="text-danger">-{diffStats.linesRemoved ?? 0}</span>
              </span>
            )}
            {nestedRepositories > 0 && <span className="truncate">· {nestedLabel}</span>}
          </button>

          <div className="flex shrink-0 items-center gap-1">
            <button
              type="button"
              onClick={onFocusTerminal}
              aria-label="Open in CLI"
              title="Open in CLI"
              className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <Terminal aria-hidden="true" className="size-3.5 shrink-0" />
            </button>
          </div>
        </div>
      </div>
    </div>
  )
}
