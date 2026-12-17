import { useId, useState } from 'react'
import {
  Check,
  CheckCircle2,
  ChevronRight,
  Clock,
  Code2,
  Hand,
  Info,
  Loader2,
  ShieldCheck,
  ShieldX,
  Wrench,
  XCircle,
} from 'lucide-react'
import { AnsiText, stripAnsi } from '../../components/AnsiText'
import { Chip } from '../../components/Chip'
import { InlineCodeText } from '../../components/InlineCodeText'
import { Markdown } from '../../components/Markdown'
import { isActive, type ApprovalChoice, type SessionDetail } from '../../lib/sessions'
import { CalmError } from './CalmError'
import { timeline, toolSummary, type ApprovalItem, type ToolItem } from './chatState'

interface Props {
  detail: SessionDetail
  busy: boolean
  onApply?: (answer: string) => void
  onDecide: (requestId: string, choice: ApprovalChoice) => void
}

function formatToolInput(input: unknown): string | null {
  if (input === null || input === undefined) {
    return null
  }

  if (typeof input === 'string') {
    const trimmed = input.trim()
    return trimmed.length > 0 ? trimmed : null
  }

  if (typeof input === 'object') {
    if (Array.isArray(input) && input.length === 0) {
      return null
    }

    if (!Array.isArray(input) && Object.keys(input as Record<string, unknown>).length === 0) {
      return null
    }

    try {
      return JSON.stringify(input, null, 2)
    } catch {
      return String(input)
    }
  }

  return String(input)
}

/** Messages, tool calls, approvals and notices of one session in seq order. */
export function ChatTimeline({ detail, busy, onDecide, onApply }: Props) {
  const live = isActive(detail.session.status)

  return (
    <ol role="log" aria-label="Conversation" aria-live="polite" className="flex flex-col gap-5 py-2">
      {timeline(detail).map((item) => {
        if (item.kind === 'message') {
          const m = item.message

          if (m.role === 'user') {
            return (
              <li key={m.id} className="flex flex-col items-end gap-1">
                <p className="max-w-[85%] whitespace-pre-wrap break-words rounded-[16px] bg-muted px-3.5 py-2.5 text-[14px] leading-[1.55] text-foreground">
                  {m.content}
                </p>
                {m.status === 'queued' && (
                  <span className="inline-flex items-center gap-1.5 text-[12px] text-muted-foreground">
                    <Clock aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>Queued, sent when the current turn ends</span>
                  </span>
                )}
              </li>
            )
          }

          return (
            <li key={m.id} className="flex flex-col gap-2 py-0.5">
              <Markdown text={m.content} className="text-[14px] leading-[1.6] text-foreground" />
              {onApply && detail.session.mode === 'ask' && m.role === 'assistant' && m.status === 'complete' && m.content.trim() && (
                <button
                  type="button"
                  disabled={busy}
                  onClick={() => onApply(stripAnsi(m.content))}
                  className="inline-flex h-8 cursor-pointer items-center gap-1.5 self-start rounded-pill border border-border bg-card px-3 text-[13px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                >
                  <Code2 aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
                  <span>Apply as code change</span>
                </button>
              )}
              {m.status === 'partial' && live && (
                <span className="inline-flex items-center gap-1.5 text-[12px] text-running">
                  <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                  <span>Writing…</span>
                </span>
              )}
            </li>
          )
        }

        if (item.kind === 'tool') {
          return <ToolRow key={`tool-${item.seq}`} item={item} live={live} />
        }

        if (item.kind === 'approval') {
          return (
            <ApprovalCard
              key={`approval-${item.requestId}`}
              item={item}
              pending={detail.session.status === 'awaitingApproval'}
              busy={busy}
              onDecide={onDecide}
            />
          )
        }

        if (item.tone === 'danger') {
          return (
            <li key={`notice-${item.seq}`}>
              <CalmError message={item.text} />
            </li>
          )
        }

        return (
          <li
            key={`notice-${item.seq}`}
            className={`flex items-start gap-2 rounded-input px-2.5 py-1.5 text-[13px] ${
              item.tone === 'policy' ? 'border border-warning/35 bg-warning/10 text-foreground' : 'text-muted-foreground'
            }`}
          >
            {item.tone === 'policy' ? (
              <ShieldX aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
            ) : (
              <Info aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-muted-foreground" />
            )}
            <span className="whitespace-pre-wrap break-words">
              <InlineCodeText text={item.text} />
            </span>
          </li>
        )
      })}
    </ol>
  )
}

function ToolRow({ item, live }: { item: ToolItem; live: boolean }) {
  const [open, setOpen] = useState(false)
  const panelId = useId()
  const summary = toolSummary(item.input)
  const formattedInput = formatToolInput(item.input)
  const state = item.output === null ? (live ? 'running' : 'unknown') : item.isError ? 'failed' : 'done'

  return (
    <li className="text-[13px]">
      <button
        type="button"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={() => setOpen((current) => !current)}
        className="flex w-full cursor-pointer items-center gap-2 rounded-input px-2 py-1 text-left text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted/70 hover:text-foreground"
      >
        <ChevronRight
          aria-hidden="true"
          className={`size-3.5 shrink-0 text-muted-foreground transition-transform duration-150 ease-out ${open ? 'rotate-90' : ''}`}
        />
        <Wrench aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
        <span className="shrink-0 font-medium">{item.name}</span>
        {summary ? (
          <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-muted-foreground" title={summary}>
            {summary}
          </span>
        ) : (
          <span className="flex-1" />
        )}
        {state === 'running' && (
          <span className="inline-flex shrink-0 items-center gap-1 text-[12px] text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-3.5 text-running animate-spin motion-reduce:animate-none" />
            <span>Running</span>
          </span>
        )}
        {state === 'done' && (
          <span className="inline-flex shrink-0 items-center gap-1 text-[12px] text-muted-foreground">
            <Check aria-hidden="true" className="size-3.5 text-success" />
            <span>Done</span>
          </span>
        )}
        {state === 'failed' && (
          <span className="inline-flex shrink-0 items-center gap-1 text-[12px] text-danger">
            <XCircle aria-hidden="true" className="size-3.5 text-danger" />
            <span>Failed</span>
          </span>
        )}
      </button>
      {open && (
        <div id={panelId} className="mt-1.5 ml-5 flex flex-col gap-2.5 rounded-card border border-border bg-card p-3">
          {formattedInput && (
            <div className="flex flex-col gap-1">
              <span className="text-[12px] font-semibold text-muted-foreground">Arguments</span>
              <pre className="max-h-40 overflow-auto whitespace-pre-wrap break-words rounded-input bg-muted px-2.5 py-2 font-mono text-[12.5px] leading-[1.5] text-foreground">
                {formattedInput}
              </pre>
            </div>
          )}
          <div className="flex flex-col gap-1">
            <span className="text-[12px] font-semibold text-muted-foreground">Output</span>
            <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-words rounded-input bg-muted px-2.5 py-2 font-mono text-[12.5px] leading-[1.5] text-foreground">
              {item.output ? <AnsiText text={item.output} /> : 'No output.'}
            </pre>
          </div>
        </div>
      )}
    </li>
  )
}

const decideButton =
  'inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[13px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50'

const scopeLabel: Record<'once' | 'ticket' | 'project', string> = {
  once: 'Allowed once',
  ticket: 'Allowed for this ticket',
  project: 'Allowed for the project',
}

function ApprovalCard({ item, pending, busy, onDecide }: { item: ApprovalItem; pending: boolean; busy: boolean; onDecide: Props['onDecide'] }) {
  const summary = toolSummary(item.input)

  return (
    <li className="flex flex-col gap-2.5 rounded-card border border-warning/45 bg-card p-3.5 text-[13px] shadow-card">
      <p className="flex items-center gap-2 font-semibold text-foreground">
        <Hand aria-hidden="true" className="size-4 shrink-0 text-warning" />
        <span>The agent asks to use {item.toolName || 'a tool'}</span>
      </p>
      {item.description && <p className="whitespace-pre-wrap break-words text-foreground">{item.description}</p>}
      {summary && (
        <pre className="whitespace-pre-wrap break-all rounded-input bg-muted px-2.5 py-1.5 font-mono text-[12.5px] text-foreground">{summary}</pre>
      )}
      {item.reason && (
        <p className="text-[13px] text-muted-foreground">
          <InlineCodeText text={item.reason} />
        </p>
      )}
      {item.decision === null ? (
        pending ? (
          <div role="group" aria-label="Decision" className="flex flex-wrap gap-2">
            <button
              type="button"
              onClick={() => onDecide(item.requestId, 'once')}
              disabled={busy}
              className="inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill bg-primary px-3.5 text-[13px] font-medium text-primary-foreground transition-opacity duration-150 ease-out hover:opacity-92 disabled:cursor-not-allowed disabled:opacity-50"
            >
              <ShieldCheck aria-hidden="true" className="size-3.5" /> Allow once
            </button>
            {item.canRemember && (
              <>
                <button type="button" onClick={() => onDecide(item.requestId, 'ticket')} disabled={busy} className={decideButton}>
                  Allow for this ticket
                </button>
                <button type="button" onClick={() => onDecide(item.requestId, 'project')} disabled={busy} className={decideButton}>
                  Allow for project
                </button>
              </>
            )}
            <button type="button" onClick={() => onDecide(item.requestId, 'deny')} disabled={busy} className={decideButton}>
              <ShieldX aria-hidden="true" className="size-3.5 text-danger" /> Deny
            </button>
          </div>
        ) : (
          <span className="text-[12px] text-muted-foreground">No longer pending.</span>
        )
      ) : item.decision === 'allow' ? (
        <Chip tone="success" icon={CheckCircle2} className="self-start">
          {scopeLabel[item.scope ?? 'once']}
        </Chip>
      ) : (
        <Chip tone="danger" icon={XCircle} className="self-start">
          Denied
        </Chip>
      )}
    </li>
  )
}
