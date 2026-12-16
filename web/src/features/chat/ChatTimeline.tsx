import { AlertTriangle, Check, CheckCircle2, Clock, Hand, Info, Loader2, ShieldCheck, ShieldX, Wrench, XCircle } from 'lucide-react'
import { isActive, type ApprovalChoice, type SessionDetail } from '../../lib/sessions'
import { timeline, toolSummary, type ApprovalItem, type ToolItem } from './chatState'
import { AnsiText, stripAnsi } from '../../components/AnsiText'
import { Markdown } from '../../components/Markdown'

interface Props {
  detail: SessionDetail
  busy: boolean
  onApply?: (answer: string) => void
  onDecide: (requestId: string, choice: ApprovalChoice) => void
}

/** Messages, tool calls, approvals and problems of one session in seq order. Text is rendered as plain text, never HTML. */
export function ChatTimeline({ detail, busy, onDecide, onApply }: Props) {
  const live = isActive(detail.session.status)

  return (
    <ol role="log" aria-label="Conversation" aria-live="polite" className="flex flex-col gap-3">
      {timeline(detail).map((item) => {
        if (item.kind === 'message') {
          const m = item.message

          if (m.role === 'user') {
            return (
              <li key={m.id} className="flex flex-col items-end gap-0.5">
                <p className="max-w-[90%] whitespace-pre-wrap break-words rounded-card bg-muted px-2.5 py-1.5 text-[13px]">{m.content}</p>
                {m.status === 'queued' && (
                  <span className="inline-flex items-center gap-1 text-[12px] text-muted-foreground">
                    <Clock aria-hidden="true" className="size-3" /> Queued, sent when the current turn ends
                  </span>
                )}
              </li>
            )
          }

          return (
            <li key={m.id} className="flex flex-col gap-0.5">
              <Markdown text={m.content} className="text-[13px] leading-relaxed" />
              {onApply && detail.session.mode === 'ask' && m.role === 'assistant' && m.status === 'complete' && m.content.trim() && (
                <button type="button" disabled={busy} onClick={() => onApply(stripAnsi(m.content))}
                  className="mt-1 self-start rounded-card border border-border px-2 py-1 text-[12px] hover:bg-muted disabled:opacity-50">
                  Apply as code change
                </button>
              )}
              {m.status === 'partial' && live && (
                <span className="inline-flex items-center gap-1 text-[12px] text-running">
                  <Loader2 aria-hidden="true" className="size-3 animate-spin motion-reduce:animate-none" /> Writing…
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

        return (
          <li
            key={`notice-${item.seq}`}
            role={item.tone === 'danger' ? 'alert' : undefined}
            className={`flex items-start gap-1.5 text-[12px] ${item.tone === 'muted' ? 'text-muted-foreground' : 'text-danger'}`}
          >
            {item.tone === 'danger' ? (
              <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
            ) : item.tone === 'policy' ? (
              <ShieldX aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
            ) : (
              <Info aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
            )}
            <span className="whitespace-pre-wrap break-words">{item.text}</span>
          </li>
        )
      })}
    </ol>
  )
}

function ToolRow({ item, live }: { item: ToolItem; live: boolean }) {
  const summary = toolSummary(item.input)
  const state =
    item.output === null ? (live ? 'running' : 'unknown') : item.isError ? 'failed' : 'done'

  return (
    <li className="rounded-card border border-border text-[12px]">
      <details>
        <summary className="flex cursor-pointer list-none items-center gap-1.5 px-2 py-1 hover:bg-muted">
          <Wrench aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
          <span className="font-semibold">{item.name}</span>
          <span className="min-w-0 flex-1 truncate font-mono text-muted-foreground" title={summary}>
            {summary}
          </span>
          {state === 'running' && (
            <span className="inline-flex items-center gap-1 text-running">
              <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" /> Running
            </span>
          )}
          {state === 'done' && (
            <span className="inline-flex items-center gap-1 text-success">
              <Check aria-hidden="true" className="size-3.5" /> Done
            </span>
          )}
          {state === 'failed' && (
            <span className="inline-flex items-center gap-1 text-danger">
              <XCircle aria-hidden="true" className="size-3.5" /> Failed
            </span>
          )}
        </summary>
        <pre className="max-h-64 overflow-auto whitespace-pre-wrap break-words border-t border-border px-2 py-1 font-mono text-[12px] text-muted-foreground">
          {item.output ? <AnsiText text={item.output} /> : 'No output.'}
        </pre>
      </details>
    </li>
  )
}

const decideButton =
  'inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2.5 font-semibold hover:bg-muted disabled:opacity-50'

const scopeLabel: Record<'once' | 'ticket' | 'project', string> = {
  once: 'Allowed once',
  ticket: 'Allowed for this ticket',
  project: 'Allowed for the project',
}

function ApprovalCard({ item, pending, busy, onDecide }: { item: ApprovalItem; pending: boolean; busy: boolean; onDecide: Props['onDecide'] }) {
  const summary = toolSummary(item.input)

  return (
    <li className="flex flex-col gap-1.5 rounded-card border border-warning/60 bg-warning/5 p-2 text-[12px]">
      <p className="flex items-center gap-1.5 font-semibold text-warning">
        <Hand aria-hidden="true" className="size-3.5" /> The agent asks to use {item.toolName || 'a tool'}
      </p>
      {item.description && <p className="whitespace-pre-wrap break-words">{item.description}</p>}
      {summary && <pre className="whitespace-pre-wrap break-all rounded-input bg-muted px-2 py-1 font-mono text-[12.5px]">{summary}</pre>}
      {item.reason && <p className="text-muted-foreground">{item.reason}</p>}
      {item.decision === null ? (
        pending ? (
          <div role="group" aria-label="Decision" className="flex flex-wrap gap-2">
            <button
              type="button"
              onClick={() => onDecide(item.requestId, 'once')}
              disabled={busy}
              className="inline-flex h-7 items-center gap-1.5 rounded-card bg-primary px-2.5 font-semibold text-primary-foreground disabled:opacity-50"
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
              <ShieldX aria-hidden="true" className="size-3.5" /> Deny
            </button>
          </div>
        ) : (
          <span className="text-muted-foreground">No longer pending.</span>
        )
      ) : item.decision === 'allow' ? (
        <span className="inline-flex items-center gap-1 text-success">
          <CheckCircle2 aria-hidden="true" className="size-3.5" /> {scopeLabel[item.scope ?? 'once']}
        </span>
      ) : (
        <span className="inline-flex items-center gap-1 text-danger">
          <XCircle aria-hidden="true" className="size-3.5" /> Denied
        </span>
      )}
    </li>
  )
}
