import { memo } from 'react'

export interface AnsiSpan {
  text: string
  tone: string | null
  bold: boolean
}

// SGR colours mapped to theme tokens (works in both themes, no inline styles under the strict CSP).
const TONES: Record<number, string> = {
  30: 'text-muted-foreground',
  31: 'text-danger',
  32: 'text-success',
  33: 'text-warning',
  34: 'text-running',
  35: 'text-link',
  36: 'text-running',
  37: 'text-foreground',
  90: 'text-muted-foreground',
  91: 'text-danger',
  92: 'text-success',
  93: 'text-warning',
  94: 'text-running',
  95: 'text-link',
  96: 'text-running',
  97: 'text-foreground',
}

// CSI sequences (colours, cursor moves, erase…) and OSC sequences (titles, hyperlinks).
// eslint-disable-next-line no-control-regex
const ESCAPES = /\u001b\[([0-9;?]*)([A-Za-z])|\u001b\][^\u0007\u001b]*(?:\u0007|\u001b\\)/g

// Broad ANSI strip pattern for prose/Markdown: CSI, OSC, charset and 2-byte ESC sequences.
// eslint-disable-next-line no-control-regex
const ANSI_STRIP = /\u001b\[[0-9;?]*[ -/]*[@-~]|\u001b\][^\u0007\u001b]*(?:\u0007|\u001b\\)|\u001b\([A-Za-z0-9]|\u001b[@-Z\\-_]/g

/** Strips terminal ANSI escape sequences while preserving surrounding text and Markdown. */
export function stripAnsi(input: string): string {
  return input.replace(ANSI_STRIP, '')
}

/** Test/tool output → styled spans. Only SGR colour/bold is kept; carriage-return progress lines keep their last state. */
export function parseAnsi(input: string): AnsiSpan[] {
  const text = input
    .split('\n')
    .map((line) => {
      const parts = line.split('\r')
      return parts.length > 1 && parts[parts.length - 1] === '' ? (parts[parts.length - 2] ?? '') : parts[parts.length - 1]!
    })
    .join('\n')
  const spans: AnsiSpan[] = []
  let tone: string | null = null
  let bold = false
  let last = 0

  const push = (s: string) => {
    if (s) {
      spans.push({ text: s, tone, bold })
    }
  }

  for (const m of text.matchAll(ESCAPES)) {
    push(text.slice(last, m.index))
    last = m.index + m[0].length
    if (m[2] !== 'm') {
      continue
    }

    const codes = (m[1] || '0').split(';').map((c) => Number(c || '0'))
    for (let i = 0; i < codes.length; i++) {
      const c = codes[i]!
      if (c === 0) {
        tone = null
        bold = false
      } else if (c === 1) {
        bold = true
      } else if (c === 22) {
        bold = false
      } else if (c === 39) {
        tone = null
      } else if (c === 38 || c === 48) {
        i += codes[i + 1] === 5 ? 2 : 4 // 256-colour / truecolour: skipped, keep the default tone
      } else if (TONES[c]) {
        tone = TONES[c]
      }
    }
  }

  push(text.slice(last))
  return spans
}

export const AnsiText = memo(function AnsiText({ text }: { text: string }) {
  return (
    <>
      {parseAnsi(text).map((s, i) =>
        s.tone || s.bold ? (
          <span key={i} className={`${s.tone ?? ''} ${s.bold ? 'font-semibold' : ''}`}>
            {s.text}
          </span>
        ) : (
          s.text
        ),
      )}
    </>
  )
})
