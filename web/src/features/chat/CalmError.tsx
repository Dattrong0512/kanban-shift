import { XCircle, type LucideIcon } from 'lucide-react'
import { AnsiText } from '../../components/AnsiText'
import { Disclosure } from '../../components/Disclosure'
import { InlineCodeText } from '../../components/InlineCodeText'

interface ParsedError {
  summary: string
  detail: string | null
}

/**
 * Splits a raw error or CLI message into one concise headline and optional technical detail
 * tucked behind a "Details" Disclosure.
 */
function splitError(message: string, explicitDetail?: string | null): ParsedError {
  const trimmed = message.trim()
  const lines = trimmed
    .split(/\r?\n/)
    .map((line) => line.trimEnd())
    .filter((line, index) => index === 0 || line.trim().length > 0)

  const firstLine = (lines[0] ?? '').trim() || 'Something went wrong.'
  const extraLines = lines.slice(1).join('\n').trim()
  const extraDetail = explicitDetail?.trim() ?? ''

  let summary = firstLine
  const detailParts: string[] = []

  if (firstLine.length > 180) {
    const sentenceEnd = firstLine.indexOf('. ', 40)

    if (sentenceEnd > 0 && sentenceEnd <= 170) {
      summary = firstLine.slice(0, sentenceEnd + 1)
    } else {
      summary = `${firstLine.slice(0, 160).trimEnd()}…`
    }

    detailParts.push(trimmed)
  } else if (extraLines) {
    detailParts.push(extraLines)
  }

  if (extraDetail) {
    detailParts.push(extraDetail)
  }

  const detail = detailParts.length > 0 ? detailParts.join('\n\n') : null
  return { summary, detail }
}

interface CalmErrorProps {
  message: string
  detail?: string | null
  actionLabel?: string
  actionIcon?: LucideIcon
  actionPrimary?: boolean
  actionDisabled?: boolean
  onAction?: () => void
}

/**
 * Calm error bar: single concise description + optional fix button, with technical output tucked behind "Details".
 */
export function CalmError({
  message,
  detail: explicitDetail,
  actionLabel,
  actionIcon: ActionIcon,
  actionPrimary = false,
  actionDisabled = false,
  onAction,
}: CalmErrorProps) {
  const { summary, detail } = splitError(message, explicitDetail)

  return (
    <div role="alert" className="flex flex-col gap-2 rounded-card border border-danger/35 bg-danger/10 px-3 py-2 text-[13px] text-foreground">
      <div className="flex items-center gap-2">
        <XCircle aria-hidden="true" className="size-4 shrink-0 text-danger" />
        <p className="min-w-0 flex-1 break-words leading-snug text-foreground">
          <InlineCodeText text={summary} />
        </p>
        {actionLabel && onAction && (
          <button
            type="button"
            onClick={onAction}
            disabled={actionDisabled}
            className={`inline-flex h-8 shrink-0 cursor-pointer items-center gap-1.5 rounded-pill px-3 text-[13px] font-medium transition-[background-color,border-color,color,opacity] duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50 ${
              actionPrimary
                ? 'bg-primary text-primary-foreground hover:opacity-92'
                : 'border border-border bg-card text-foreground shadow-card hover:bg-muted'
            }`}
          >
            {ActionIcon && <ActionIcon aria-hidden="true" className="size-3.5 shrink-0" />}
            <span>{actionLabel}</span>
          </button>
        )}
      </div>
      {detail && (
        <Disclosure title="Details" className="border-danger/25 bg-card">
          <pre className="max-h-48 overflow-auto whitespace-pre-wrap break-words font-mono text-[12.5px] leading-[1.5] text-foreground">
            <AnsiText text={detail} />
          </pre>
        </Disclosure>
      )}
    </div>
  )
}
