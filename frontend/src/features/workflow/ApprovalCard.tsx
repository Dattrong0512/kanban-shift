import { Hand, Loader2, ShieldCheck, ShieldX, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { InlineCodeText } from '../../components/InlineCodeText'
import type { ApprovalChoice, PendingApproval } from '../../lib/sessions'

export interface ApprovalCardProps {
  sessionId: string
  approval: PendingApproval
  busy?: boolean
  error?: string | null
  onDecide: (sessionId: string, requestId: string, choice: ApprovalChoice) => void | Promise<void>
}

/** Extracts the command, file path, or primary argument from a tool approval payload for concise display. */
export function formatApprovalTarget(input: unknown): string {
  if (input === null || input === undefined) {
    return ''
  }

  if (typeof input === 'string') {
    return input.trim()
  }

  if (typeof input === 'object' && !Array.isArray(input)) {
    const obj = input as Record<string, unknown>

    for (const key of ['command', 'file_path', 'filePath', 'path', 'pattern', 'url', 'query']) {
      const value = obj[key]

      if (typeof value === 'string' && value.trim().length > 0) {
        return value.trim()
      }

      if (Array.isArray(value) && value.length > 0) {
        return value.map(String).join(' ')
      }
    }

    const keys = Object.keys(obj)

    if (keys.length === 0) {
      return ''
    }

    try {
      const serialized = JSON.stringify(obj, null, 2)
      return serialized.length > 500 ? `${serialized.slice(0, 500)}…` : serialized
    } catch {
      return ''
    }
  }

  return String(input)
}

/**
 * Interactive host approval card for Ask-mode agent steps awaiting permission (D15).
 * Shows the tool name, command or file target, policy explanation, and decision buttons wired to `resolveApproval`.
 */
export function ApprovalCard({ sessionId, approval, busy = false, error = null, onDecide }: ApprovalCardProps) {
  const target = formatApprovalTarget(approval.input)
  const toolLabel = approval.toolName?.trim() || 'a tool'

  return (
    <div
      role="region"
      aria-label={`Approval request for ${toolLabel}`}
      className="flex flex-col gap-2 rounded-card border border-warning/45 bg-card p-3 text-[13px] shadow-card"
    >
      <p className="flex items-center gap-2 font-semibold text-foreground">
        <Hand aria-hidden="true" className="size-4 shrink-0 text-warning" />
        <span>The agent asks to use {toolLabel}</span>
      </p>

      {approval.description && <p className="whitespace-pre-wrap break-words text-foreground">{approval.description}</p>}

      {target && (
        <pre className="max-h-40 overflow-auto whitespace-pre-wrap break-all rounded-input bg-muted px-2.5 py-1.5 font-mono text-[12.5px] text-foreground">
          {target}
        </pre>
      )}

      {approval.reason && (
        <p className="text-[12.5px] text-muted-foreground">
          <InlineCodeText text={approval.reason} />
        </p>
      )}

      <div className="flex flex-wrap items-center gap-1.5 pt-0.5">
        <Button
          variant="primary"
          disabled={busy}
          onClick={() => void onDecide(sessionId, approval.requestId, 'once')}
          className="h-8 px-3 text-[12.5px]"
        >
          {busy ? (
            <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
          ) : (
            <ShieldCheck aria-hidden="true" className="size-3.5" />
          )}
          <span>Allow once</span>
        </Button>

        {approval.canRemember && (
          <>
            <Button
              variant="secondary"
              disabled={busy}
              onClick={() => void onDecide(sessionId, approval.requestId, 'ticket')}
              className="h-8 px-3 text-[12.5px]"
            >
              <span>Allow for this ticket</span>
            </Button>
            <Button
              variant="secondary"
              disabled={busy}
              onClick={() => void onDecide(sessionId, approval.requestId, 'project')}
              className="h-8 px-3 text-[12.5px]"
            >
              <span>Allow for project</span>
            </Button>
          </>
        )}

        <Button
          variant="secondary"
          disabled={busy}
          onClick={() => void onDecide(sessionId, approval.requestId, 'deny')}
          className="h-8 px-3 text-[12.5px]"
        >
          <ShieldX aria-hidden="true" className="size-3.5 text-danger" />
          <span>Deny</span>
        </Button>
      </div>

      {error && (
        <p role="alert" className="flex items-center gap-1.5 text-[12.5px] text-danger">
          <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{error}</span>
        </p>
      )}
    </div>
  )
}
