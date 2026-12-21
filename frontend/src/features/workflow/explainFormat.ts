import type { Column } from './workflowApi'

export const MAX_STREAM_CHARS = 12_000

const HIDDEN_REASONING_KEYS = new Set(['thought', 'thoughts', 'thinking', 'reasoning', 'internalReasoning'])

const STRUCTURED_KEY_PATTERN =
  /"(?:summary|acceptanceCriteria|questions|markdown|acMapping|findingResponses|previousFindings|verdict|findings|filesChanged|learnings|thought|thoughts|thinking|reasoning|internalReasoning)"\s*:/

/** Keeps only the newest tail of plain streaming text so long runs cannot grow UI memory without bound. */
export function appendBoundedStream(previous: string, chunk: string, maxChars = MAX_STREAM_CHARS): string {
  if (!chunk) {
    return previous
  }

  const combined = previous + chunk
  if (combined.length <= maxChars) {
    return combined
  }

  return combined.slice(combined.length - maxChars)
}

/**
 * Bounds structured or mixed streaming text without slicing the leading `{` off JSON payloads.
 * Once a JSON payload hits `maxChars`, new raw tail bytes are ignored so partial JSON never clips into readable output.
 */
export function appendBoundedStructuredStream(previous: string, chunk: string, maxChars = MAX_STREAM_CHARS): string {
  if (!chunk) {
    return previous
  }

  if (previous.length === 0) {
    return chunk.length <= maxChars ? chunk : chunk.slice(0, maxChars)
  }

  const trimmed = stripCodeFence(previous).trimStart()
  const looksStructured = trimmed.startsWith('{') || trimmed.startsWith('[') || STRUCTURED_KEY_PATTERN.test(trimmed)

  if (looksStructured) {
    if (previous.length >= maxChars) {
      return previous
    }

    const remaining = maxChars - previous.length
    return previous + (chunk.length <= remaining ? chunk : chunk.slice(0, remaining))
  }

  return appendBoundedStream(previous, chunk, maxChars)
}

function stripCodeFence(raw: string): string {
  let s = raw.trimStart()
  const openFence = /^```(?:json|JSON|javascript|js)?\s*(?:\r?\n|$)/.exec(s)
  if (openFence) {
    s = s.slice(openFence[0].length)
  }

  s = s.replace(/\r?\n?```\s*$/, '')
  return s
}

function looksLikeRawJson(text: string): boolean {
  const trimmed = text.trimStart()
  if (!trimmed) {
    return false
  }

  if (trimmed.startsWith('{') || trimmed.startsWith('[')) {
    return true
  }

  // Also catch clipped/partial JSON fragments missing the opening brace.
  return STRUCTURED_KEY_PATTERN.test(trimmed) || /^"?[a-zA-Z_][a-zA-Z0-9_]*"?\s*:\s*(?:["[{]|true|false|null|-?\d)/.test(trimmed)
}

function unescapeJsonStringFragment(raw: string): string {
  let out = ''

  for (let i = 0; i < raw.length; i++) {
    const ch = raw[i]!

    if (ch === '\\' && i + 1 < raw.length) {
      const next = raw[i + 1]!
      if (next === 'n') {
        out += '\n'
        i++
        continue
      }

      if (next === 'r') {
        out += '\r'
        i++
        continue
      }

      if (next === 't') {
        out += '\t'
        i++
        continue
      }

      if (next === '"' || next === '\\' || next === '/') {
        out += next
        i++
        continue
      }

      if (next === 'u' && i + 5 < raw.length) {
        const hex = raw.slice(i + 2, i + 6)
        if (/^[0-9a-fA-F]{4}$/.test(hex)) {
          out += String.fromCharCode(parseInt(hex, 16))
          i += 5
          continue
        }
      }

      // Drop incomplete trailing escape sequence while streaming.
      continue
    }

    if (ch === '\\') {
      break
    }

    out += ch
  }

  return out
}

function extractPartialField(text: string, fieldName: string): string | null {
  const pattern = new RegExp(`"${fieldName}"\\s*:\\s*"((?:\\\\.|[^"\\\\])*)`)
  const match = pattern.exec(text)
  if (!match) {
    return null
  }

  const value = unescapeJsonStringFragment(match[1]!).trim()
  return value.length > 0 ? value : null
}

function extractPartialStringArray(text: string, fieldName: string): string[] {
  const pattern = new RegExp(`"${fieldName}"\\s*:\\s*\\[([^\\]]*)`)
  const block = pattern.exec(text)
  if (!block) {
    return []
  }

  const items: string[] = []
  const itemRegex = /"((?:\\.|[^"\\])*)"/g
  let match: RegExpExecArray | null = itemRegex.exec(block[1]!)

  while (match) {
    const item = unescapeJsonStringFragment(match[1]!).trim()
    if (item.length > 0) {
      items.push(item)
    }

    match = itemRegex.exec(block[1]!)
  }

  return items
}

export interface ReadableExplainPreview {
  summary: string | null
  questions: string[]
  rawFallback: string | null
}

/**
 * Formats streamed or completed structured step output into readable text.
 * Never renders raw, fenced, partial, or clipped JSON syntax, typed objects, or hidden reasoning/thinking fields.
 */
export function formatReadableStepStream(text: string, step: Column | string | null = 'explain'): ReadableExplainPreview {
  const cleaned = stripCodeFence(text)
  const trimmed = cleaned.trim()
  if (!trimmed) {
    return { summary: null, questions: [], rawFallback: null }
  }

  const primaryField = step === 'plan' ? 'markdown' : 'summary'
  const includeQuestions = !step || step === 'explain'

  if (trimmed.startsWith('{')) {
    try {
      const parsed = JSON.parse(trimmed) as Record<string, unknown>
      if (parsed && typeof parsed === 'object') {
        const primaryValue = parsed[primaryField]
        const summary = typeof primaryValue === 'string' && primaryValue.trim().length > 0 ? primaryValue.trim() : null
        const questions =
          includeQuestions && Array.isArray(parsed.questions)
            ? parsed.questions.filter((q): q is string => typeof q === 'string' && q.trim().length > 0).map((q) => q.trim())
            : []
        if (summary || questions.length > 0) {
          return { summary, questions, rawFallback: null }
        }

        return { summary: null, questions: [], rawFallback: null }
      }
    } catch {
      // Partial JSON while streaming — extract visible fields progressively below.
    }
  }

  if (looksLikeRawJson(trimmed)) {
    const summary = extractPartialField(trimmed, primaryField)
    const questions = includeQuestions ? extractPartialStringArray(trimmed, 'questions') : []
    return { summary, questions, rawFallback: null }
  }

  // Ordinary readable prose is allowed; strip any fenced JSON block inside it so raw JSON never leaks.
  const withoutJsonFences = cleaned.replace(/```(?:json|JSON)\s*[\s\S]*?(?:```|$)/g, '').trim()
  if (!withoutJsonFences || looksLikeRawJson(withoutJsonFences)) {
    return { summary: null, questions: [], rawFallback: null }
  }

  return { summary: null, questions: [], rawFallback: withoutJsonFences }
}

export function formatReadableExplainStream(text: string): ReadableExplainPreview {
  return formatReadableStepStream(text, 'explain')
}

/** Extracts safe user-visible delta text from a SessionEvent payload, dropping hidden reasoning/thinking payloads. */
export function extractVisibleStreamText(eventType: string, data: Record<string, unknown> | null | undefined): string | null {
  if (!data || (eventType !== 'delta' && eventType !== 'message')) {
    return null
  }

  if (typeof data.channel === 'string' && HIDDEN_REASONING_KEYS.has(data.channel)) {
    return null
  }

  if (typeof data.kind === 'string' && HIDDEN_REASONING_KEYS.has(data.kind)) {
    return null
  }

  if (typeof data.text !== 'string' || data.text.length === 0) {
    return null
  }

  return data.text
}
