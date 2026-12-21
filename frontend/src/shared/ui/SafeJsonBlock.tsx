import { useId, useMemo, useState } from 'react'
import { ChevronRight } from 'lucide-react'

type JsonTokenKind = 'key' | 'string' | 'number' | 'keyword' | 'punct' | 'plain'

interface JsonToken {
  kind: JsonTokenKind
  value: string
}

const TOKEN_CLASS: Record<JsonTokenKind, string> = {
  key: 'text-primary',
  string: 'text-success',
  number: 'text-running',
  keyword: 'text-warning',
  punct: 'text-muted-foreground',
  plain: 'text-foreground',
}

/** Pure JSON lexer that produces typed text tokens — rendered strictly as React text nodes (never raw HTML). */
export function tokenizeJson(source: string): JsonToken[] {
  const tokens: JsonToken[] = []
  let i = 0
  const len = source.length

  const push = (kind: JsonTokenKind, value: string) => {
    if (value.length === 0) {
      return
    }

    const prev = tokens[tokens.length - 1]
    if (prev && prev.kind === kind && kind === 'plain') {
      prev.value += value
      return
    }

    tokens.push({ kind, value })
  }

  while (i < len) {
    const ch = source[i]!

    if (ch === ' ' || ch === '\t' || ch === '\n' || ch === '\r') {
      const start = i
      while (i < len && (source[i] === ' ' || source[i] === '\t' || source[i] === '\n' || source[i] === '\r')) {
        i++
      }

      push('plain', source.slice(start, i))
      continue
    }

    if (ch === '"') {
      const start = i
      i++
      while (i < len) {
        const cur = source[i]!
        if (cur === '\\' && i + 1 < len) {
          i += 2
          continue
        }

        i++
        if (cur === '"') {
          break
        }
      }

      let lookahead = i
      while (lookahead < len && (source[lookahead] === ' ' || source[lookahead] === '\t')) {
        lookahead++
      }

      const isKey = source[lookahead] === ':'
      push(isKey ? 'key' : 'string', source.slice(start, i))
      continue
    }

    if (ch === '{' || ch === '}' || ch === '[' || ch === ']' || ch === ',' || ch === ':') {
      push('punct', ch)
      i++
      continue
    }

    if (ch === '-' || (ch >= '0' && ch <= '9')) {
      const start = i
      if (ch === '-') {
        i++
      }

      while (i < len && source[i]! >= '0' && source[i]! <= '9') {
        i++
      }

      if (i < len && source[i] === '.') {
        i++
        while (i < len && source[i]! >= '0' && source[i]! <= '9') {
          i++
        }
      }

      if (i < len && (source[i] === 'e' || source[i] === 'E')) {
        i++
        if (i < len && (source[i] === '+' || source[i] === '-')) {
          i++
        }

        while (i < len && source[i]! >= '0' && source[i]! <= '9') {
          i++
        }
      }

      push('number', source.slice(start, i))
      continue
    }

    if (source.startsWith('true', i)) {
      push('keyword', 'true')
      i += 4
      continue
    }

    if (source.startsWith('false', i)) {
      push('keyword', 'false')
      i += 5
      continue
    }

    if (source.startsWith('null', i)) {
      push('keyword', 'null')
      i += 4
      continue
    }

    push('plain', ch)
    i++
  }

  return tokens
}

function summarizeParsedJson(value: unknown): string {
  if (Array.isArray(value)) {
    return `${value.length} ${value.length === 1 ? 'item' : 'items'}`
  }

  if (value && typeof value === 'object') {
    const count = Object.keys(value).length
    return `${count} ${count === 1 ? 'key' : 'keys'}`
  }

  return 'value'
}

export interface SafeJsonBlockProps {
  label: string
  raw: string
  defaultOpen?: boolean
}

/**
 * Collapsible, indented, token-colored JSON viewer using existing design tokens and React text nodes only.
 * Never renders raw HTML or dangerouslySetInnerHTML.
 */
export function SafeJsonBlock({ label, raw, defaultOpen = false }: SafeJsonBlockProps) {
  const [open, setOpen] = useState(defaultOpen)
  const panelId = useId()

  const formatted = useMemo(() => {
    try {
      const parsed: unknown = JSON.parse(raw)
      return {
        valid: true as const,
        summary: summarizeParsedJson(parsed),
        tokens: tokenizeJson(JSON.stringify(parsed, null, 2)),
      }
    } catch {
      return {
        valid: false as const,
        summary: 'raw',
        text: raw,
      }
    }
  }, [raw])

  return (
    <div className="my-1.5 overflow-hidden rounded-card border border-border bg-card">
      <button
        type="button"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={() => setOpen((prev) => !prev)}
        className="flex w-full cursor-pointer items-center gap-1.5 px-2.5 py-1.5 text-left text-[12px] font-semibold text-foreground transition-colors duration-150 hover:bg-muted/60"
      >
        <ChevronRight
          aria-hidden="true"
          className={`size-3.5 shrink-0 text-muted-foreground transition-transform duration-150 ${open ? 'rotate-90' : ''}`}
        />
        <span>{label}</span>
        <span className="ml-auto font-mono text-[12px] font-normal text-muted-foreground">{formatted.summary}</span>
      </button>
      {open && (
        <pre
          id={panelId}
          className="max-h-72 overflow-x-auto overflow-y-auto border-t border-border bg-muted/60 p-2.5 font-mono text-[12px] leading-relaxed whitespace-pre-wrap [overflow-wrap:anywhere]"
        >
          {formatted.valid ? (
            <code>
              {formatted.tokens.map((tok, index) => (
                <span key={index} className={TOKEN_CLASS[tok.kind]}>
                  {tok.value}
                </span>
              ))}
            </code>
          ) : (
            <code className="text-foreground">{formatted.text}</code>
          )}
        </pre>
      )}
    </div>
  )
}
