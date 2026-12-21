import { memo, useMemo } from 'react'
import { ExternalLink, Image as ImageIcon, Paperclip } from 'lucide-react'
import { Markdown } from '../../shared/ui/Markdown'
import { SafeJsonBlock } from '../../shared/ui/SafeJsonBlock'

export type CommentSegment =
  | { kind: 'markdown'; text: string }
  | { kind: 'json'; label: string; raw: string }
  | { kind: 'imageLink'; alt: string; url: string }
  | { kind: 'attachment'; label: string }

function sanitizeWebUrl(raw: string | null | undefined): string | null {
  if (!raw) {
    return null
  }

  try {
    const parsed = new URL(raw.trim())
    if ((parsed.protocol !== 'https:' && parsed.protocol !== 'http:') || parsed.username || parsed.password) {
      return null
    }

    return parsed.toString()
  } catch {
    return null
  }
}

function findBalancedJsonEnd(source: string, start: number): number {
  const opener = source[start]
  if (opener !== '{' && opener !== '[') {
    return -1
  }

  const stack: string[] = [opener === '{' ? '}' : ']']
  let inString = false

  for (let i = start + 1; i < source.length; i++) {
    const ch = source[i]!

    if (inString) {
      if (ch === '\\' && i + 1 < source.length) {
        i++
        continue
      }

      if (ch === '"') {
        inString = false
      }

      continue
    }

    if (ch === '"') {
      inString = true
      continue
    }

    if (ch === '{') {
      stack.push('}')
      continue
    }

    if (ch === '[') {
      stack.push(']')
      continue
    }

    if (ch === '}' || ch === ']') {
      if (stack[stack.length - 1] !== ch) {
        return -1
      }

      stack.pop()
      if (stack.length === 0) {
        return i + 1
      }
    }
  }

  return -1
}

function inferJsonLabel(precedingText: string): string {
  const tail = precedingText.trimEnd().split('\n').slice(-2).join(' ').toLowerCase()

  if (/\brequest\b/.test(tail)) {
    return 'Request JSON'
  }

  if (/\bresponse\b/.test(tail)) {
    return 'Response JSON'
  }

  return 'JSON'
}

const TOKEN_PATTERN =
  /(```(?:json|JSON)\s*\r?\n([\s\S]*?)```)|((?:^|\n)[ \t]*(?:#{1,6}[ \t]+)?\*{0,2}(Request|Response)(?:\s+(?:body|payload|JSON))?\*{0,2}[ \t]*:?[ \t]*\r?\n?[ \t]*(?=[{[]))|(!\[([^\]\n]*)\]\((https?:\/\/[^\s)]+)\))|(\[attachment:\s*([^\]\n]+)\])/gi

function pushMarkdownSegment(segments: CommentSegment[], text: string): void {
  if (text.trim().length === 0) {
    return
  }

  const prev = segments[segments.length - 1]
  if (prev && prev.kind === 'markdown') {
    prev.text += text
    return
  }

  segments.push({ kind: 'markdown', text })
}

/**
 * Splits a Jira comment Markdown string into wrapped Markdown prose, collapsible Request/Response JSON blocks,
 * deliberate click-to-view external image links (never auto-loaded), and attachment-only ADF markers.
 */
export function splitCommentSegments(body: string): CommentSegment[] {
  const segments: CommentSegment[] = []
  const normalized = body.replace(/\r\n/g, '\n')
  TOKEN_PATTERN.lastIndex = 0

  let cursor = 0
  let match: RegExpExecArray | null = TOKEN_PATTERN.exec(normalized)

  while (match !== null) {
    const matchStart = match.index

    if (match[1] !== undefined) {
      // Fenced ```json ... ``` block
      const before = normalized.slice(cursor, matchStart)
      pushMarkdownSegment(segments, before)
      segments.push({
        kind: 'json',
        label: inferJsonLabel(before),
        raw: (match[2] ?? '').trim(),
      })
      cursor = TOKEN_PATTERN.lastIndex
    } else if (match[3] !== undefined && match[4] !== undefined) {
      // Labeled Request / Response JSON payload
      const jsonStart = matchStart + match[3].length
      const jsonEnd = findBalancedJsonEnd(normalized, jsonStart)
      if (jsonEnd > jsonStart) {
        const rawJson = normalized.slice(jsonStart, jsonEnd)
        let isValidJson: boolean
        try {
          JSON.parse(rawJson)
          isValidJson = true
        } catch {
          isValidJson = false
        }

        if (isValidJson) {
          pushMarkdownSegment(segments, normalized.slice(cursor, matchStart))
          const kindLabel = match[4].toLowerCase() === 'request' ? 'Request JSON' : 'Response JSON'
          segments.push({ kind: 'json', label: kindLabel, raw: rawJson })
          cursor = jsonEnd
          TOKEN_PATTERN.lastIndex = jsonEnd
        } else {
          pushMarkdownSegment(segments, normalized.slice(cursor, jsonStart))
          cursor = jsonStart
          TOKEN_PATTERN.lastIndex = jsonStart
        }
      }
    } else if (match[5] !== undefined) {
      // External Markdown image link -> click-to-view safe link only (D12: never auto-load remote <img>).
      const safeUrl = sanitizeWebUrl(match[7])
      pushMarkdownSegment(segments, normalized.slice(cursor, matchStart))
      if (safeUrl) {
        segments.push({
          kind: 'imageLink',
          alt: (match[6] ?? '').trim() || 'Image',
          url: safeUrl,
        })
      } else {
        pushMarkdownSegment(segments, `[image: ${(match[6] ?? '').trim() || 'Image'}]`)
      }

      cursor = TOKEN_PATTERN.lastIndex
    } else if (match[8] !== undefined) {
      // Attachment-only ADF media marker (UUID is never turned into a fake URL).
      pushMarkdownSegment(segments, normalized.slice(cursor, matchStart))
      segments.push({
        kind: 'attachment',
        label: (match[9] ?? '').trim() || 'Jira attachment',
      })
      cursor = TOKEN_PATTERN.lastIndex
    }

    match = TOKEN_PATTERN.exec(normalized)
  }

  pushMarkdownSegment(segments, normalized.slice(cursor))
  return segments
}

export interface JiraCommentBodyProps {
  body: string
  jiraUrl?: string | null
}

/**
 * Renders a Jira comment safely under D12 CSP: wrapped Markdown, collapsible token-colored JSON (text nodes only),
 * deliberate click-to-view external image links (no auto-load <img>, no referrer, no token), and Open in Jira fallback
 * for attachment-only ADF media items.
 */
export const JiraCommentBody = memo(function JiraCommentBody({ body, jiraUrl = null }: JiraCommentBodyProps) {
  const segments = useMemo(() => splitCommentSegments(body), [body])
  const safeJiraUrl = useMemo(() => sanitizeWebUrl(jiraUrl), [jiraUrl])

  if (segments.length === 0) {
    return null
  }

  return (
    <div className="flex flex-col gap-1.5 break-words [overflow-wrap:anywhere]">
      {segments.map((seg, index) => {
        if (seg.kind === 'markdown') {
          return <Markdown key={index} text={seg.text} className="text-[13px] leading-relaxed [overflow-wrap:anywhere]" />
        }

        if (seg.kind === 'json') {
          return <SafeJsonBlock key={index} label={seg.label} raw={seg.raw} />
        }

        if (seg.kind === 'imageLink') {
          return (
            <div
              key={index}
              className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-card px-2.5 py-2 text-[12.5px]"
            >
              <ImageIcon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span className="min-w-0 flex-1 truncate text-foreground">{seg.alt}</span>
              <a
                href={seg.url}
                target="_blank"
                rel="noreferrer noopener"
                className="inline-flex shrink-0 items-center gap-1 font-medium text-link underline"
              >
                <span>View image</span>
                <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
              </a>
            </div>
          )
        }

        return (
          <div
            key={index}
            className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-card px-2.5 py-2 text-[12.5px]"
          >
            <Paperclip aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            <span className="min-w-0 flex-1 truncate text-foreground">{seg.label}</span>
            {safeJiraUrl ? (
              <a
                href={safeJiraUrl}
                target="_blank"
                rel="noreferrer noopener"
                className="inline-flex shrink-0 items-center gap-1 font-medium text-link underline"
              >
                <span>Open in Jira</span>
                <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
              </a>
            ) : (
              <span className="shrink-0 text-[12px] text-muted-foreground">View in Jira</span>
            )}
          </div>
        )
      })}
    </div>
  )
})
