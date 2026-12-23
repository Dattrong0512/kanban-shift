import hljs from 'highlight.js/lib/core'
import bash from 'highlight.js/lib/languages/bash'
import csharp from 'highlight.js/lib/languages/csharp'
import css from 'highlight.js/lib/languages/css'
import dockerfile from 'highlight.js/lib/languages/dockerfile'
import go from 'highlight.js/lib/languages/go'
import java from 'highlight.js/lib/languages/java'
import javascript from 'highlight.js/lib/languages/javascript'
import json from 'highlight.js/lib/languages/json'
import markdown from 'highlight.js/lib/languages/markdown'
import powershell from 'highlight.js/lib/languages/powershell'
import python from 'highlight.js/lib/languages/python'
import rust from 'highlight.js/lib/languages/rust'
import sql from 'highlight.js/lib/languages/sql'
import typescript from 'highlight.js/lib/languages/typescript'
import xml from 'highlight.js/lib/languages/xml'
import yaml from 'highlight.js/lib/languages/yaml'

export const CORE_HIGHLIGHT_LANGUAGES = [
  'typescript',
  'javascript',
  'csharp',
  'json',
  'css',
  'xml',
  'bash',
  'powershell',
  'sql',
  'yaml',
  'markdown',
  'python',
  'go',
  'rust',
  'java',
  'dockerfile',
] as const

hljs.registerLanguage('typescript', typescript)
hljs.registerLanguage('javascript', javascript)
hljs.registerLanguage('csharp', csharp)
hljs.registerLanguage('json', json)
hljs.registerLanguage('css', css)
hljs.registerLanguage('xml', xml)
hljs.registerLanguage('bash', bash)
hljs.registerLanguage('powershell', powershell)
hljs.registerLanguage('sql', sql)
hljs.registerLanguage('yaml', yaml)
hljs.registerLanguage('markdown', markdown)
hljs.registerLanguage('python', python)
hljs.registerLanguage('go', go)
hljs.registerLanguage('rust', rust)
hljs.registerLanguage('java', java)
hljs.registerLanguage('dockerfile', dockerfile)

export interface HighlightToken {
  text: string
  className: string | null
}

export type HighlightedLine = readonly HighlightToken[]

/**
 * External syntax highlighter adapter (for example `highlight.js/lib/core`).
 * May return either pre-split per-line tokens or a highlight.js HTML string
 * (which is parsed into plain token objects without using DOM innerHTML).
 */
export type SyntaxHighlighterFn = (
  code: string,
  language: string,
) => readonly HighlightedLine[] | string | null

export const HIGHLIGHT_CACHE_MAX_FILES = 200
export const HIGHLIGHT_MAX_LINES_PER_FILE = 4000
export const HIGHLIGHT_MAX_LINE_LENGTH = 2000

/** Simple bounded LRU cache preserving O(1) get/set via Map insertion order. */
export class LruCache<K, V> {
  private readonly capacity: number
  private readonly entries = new Map<K, V>()

  constructor(capacity: number) {
    this.capacity = Math.max(1, capacity)
  }

  get size(): number {
    return this.entries.size
  }

  get(key: K): V | undefined {
    const value = this.entries.get(key)

    if (value === undefined) {
      return undefined
    }

    this.entries.delete(key)
    this.entries.set(key, value)
    return value
  }

  set(key: K, value: V): void {
    if (this.entries.has(key)) {
      this.entries.delete(key)
    } else if (this.entries.size >= this.capacity) {
      const oldest = this.entries.keys().next()

      if (!oldest.done) {
        this.entries.delete(oldest.value)
      }
    }

    this.entries.set(key, value)
  }

  clear(): void {
    this.entries.clear()
  }
}

const EXTENSION_TO_LANGUAGE: Record<string, string> = {
  ts: 'typescript',
  tsx: 'typescript',
  mts: 'typescript',
  cts: 'typescript',
  js: 'javascript',
  jsx: 'javascript',
  mjs: 'javascript',
  cjs: 'javascript',
  cs: 'csharp',
  csx: 'csharp',
  json: 'json',
  jsonc: 'json',
  css: 'css',
  scss: 'css',
  less: 'css',
  html: 'xml',
  htm: 'xml',
  xml: 'xml',
  svg: 'xml',
  csproj: 'xml',
  slnx: 'xml',
  props: 'xml',
  targets: 'xml',
  xaml: 'xml',
  config: 'xml',
  sql: 'sql',
  sh: 'bash',
  bash: 'bash',
  zsh: 'bash',
  ps1: 'powershell',
  psm1: 'powershell',
  psd1: 'powershell',
  yml: 'yaml',
  yaml: 'yaml',
  md: 'markdown',
  mdx: 'markdown',
  py: 'python',
  pyw: 'python',
  pyi: 'python',
  go: 'go',
  rs: 'rust',
  java: 'java',
  dockerfile: 'dockerfile',
}

/** Detects a normalized language key from a repository file path. */
export function detectLanguage(filePath: string): string | null {
  const normalized = filePath.replace(/\\/g, '/').toLowerCase()
  const baseName = normalized.split('/').at(-1) ?? ''

  if (!baseName) {
    return null
  }

  if (baseName === 'dockerfile' || baseName.startsWith('dockerfile.')) {
    return 'dockerfile'
  }

  const dot = baseName.lastIndexOf('.')

  if (dot < 0 || dot === baseName.length - 1) {
    return null
  }

  const ext = baseName.slice(dot + 1)
  return EXTENSION_TO_LANGUAGE[ext] ?? null
}

let registeredHighlighter: SyntaxHighlighterFn | null = null
const highlightCache = new LruCache<string, readonly HighlightedLine[]>(HIGHLIGHT_CACHE_MAX_FILES)

function highlightWithHljs(code: string, language: string): string | null {
  const resolved = language === 'html' ? 'xml' : language

  if (!hljs.getLanguage(resolved)) {
    return null
  }

  return hljs.highlight(code, { language: resolved, ignoreIllegals: true }).value
}

/**
 * Registers a custom syntax highlighter override.
 * Pass `null` to restore the default `highlight.js/lib/core` highlighter (with CSP-safe tokenizer fallback).
 */
export function registerSyntaxHighlighter(fn: SyntaxHighlighterFn | null): void {
  registeredHighlighter = fn
  highlightCache.clear()
}

export function clearHighlightCache(): void {
  highlightCache.clear()
}

export function getHighlightCacheSize(): number {
  return highlightCache.size
}

const SAFE_HLJS_CLASS = /^hljs-[a-z0-9_-]+$/i
const SAFE_HLJS_SUBSCOPE_CLASS = /^[a-z][a-z0-9]*__?$/i

function decodeHtmlEntities(input: string): string {
  if (!input.includes('&')) {
    return input
  }

  return input.replace(/&(lt|gt|amp|quot|#x27|#39|#x2F);/gi, (match, code: string) => {
    switch (code.toLowerCase()) {
      case 'lt':
        return '<'
      case 'gt':
        return '>'
      case 'amp':
        return '&'
      case 'quot':
        return '"'
      case '#x27':
      case '#39':
        return "'"
      case '#x2f':
        return '/'
      default:
        return match
    }
  })
}

function pushToken(line: HighlightToken[], text: string, className: string | null): void {
  if (!text) {
    return
  }

  const last = line[line.length - 1]

  if (last && last.className === className) {
    last.text += text
    return
  }

  line.push({ text, className })
}

/**
 * Pure-string parser for `highlight.js` HTML output (`<span class="hljs-...">...</span>`).
 * Never invokes DOM HTML parsing or `dangerouslySetInnerHTML`, preserving strict D12 CSP.
 */
export function parseHljsHtmlToLines(html: string): HighlightedLine[] {
  const lines: HighlightToken[][] = [[]]
  const classStack: (string | null)[] = []
  const tagPattern = /<span\s+class="([^"]+)"\s*>|<\/span>/gi
  let cursor = 0

  const emitText = (raw: string) => {
    if (!raw) {
      return
    }

    const decoded = decodeHtmlEntities(raw)
    const activeClass = classStack.length > 0 ? classStack[classStack.length - 1]! : null
    const parts = decoded.split('\n')

    for (let i = 0; i < parts.length; i += 1) {
      if (i > 0) {
        lines.push([])
      }

      const segment = parts[i]!

      if (segment.length > 0) {
        pushToken(lines[lines.length - 1]!, segment, activeClass)
      }
    }
  }

  let match: RegExpExecArray | null = tagPattern.exec(html)

  while (match !== null) {
    if (match.index > cursor) {
      emitText(html.slice(cursor, match.index))
    }

    if (match[0].startsWith('</')) {
      if (classStack.length > 0) {
        classStack.pop()
      }
    } else {
      const rawClasses = (match[1] ?? '').split(/\s+/).filter(Boolean)
      const hasPrimaryHljs = rawClasses.some((cls) => SAFE_HLJS_CLASS.test(cls))
      const classes = hasPrimaryHljs
        ? rawClasses.filter((cls) => SAFE_HLJS_CLASS.test(cls) || SAFE_HLJS_SUBSCOPE_CLASS.test(cls))
        : []
      classStack.push(classes.length > 0 ? classes.join(' ') : null)
    }

    cursor = match.index + match[0].length
    match = tagPattern.exec(html)
  }

  if (cursor < html.length) {
    emitText(html.slice(cursor))
  }

  return lines
}

const TS_JS_KEYWORDS = new Set([
  'async', 'await', 'break', 'case', 'catch', 'class', 'const', 'continue', 'debugger',
  'default', 'delete', 'do', 'else', 'enum', 'export', 'extends', 'finally', 'for', 'from',
  'function', 'get', 'if', 'implements', 'import', 'in', 'instanceof', 'interface', 'let',
  'new', 'of', 'override', 'private', 'protected', 'public', 'readonly', 'return', 'set',
  'static', 'super', 'switch', 'this', 'throw', 'try', 'type', 'typeof', 'var', 'void',
  'while', 'with', 'yield', 'as', 'satisfies', 'keyof', 'infer', 'declare', 'namespace',
])

const CS_KEYWORDS = new Set([
  'abstract', 'as', 'async', 'await', 'base', 'break', 'case', 'catch', 'checked', 'class',
  'const', 'continue', 'default', 'delegate', 'do', 'else', 'enum', 'event', 'explicit',
  'extern', 'finally', 'fixed', 'for', 'foreach', 'goto', 'if', 'implicit', 'in', 'init',
  'interface', 'internal', 'is', 'lock', 'namespace', 'new', 'operator', 'out', 'override',
  'params', 'partial', 'private', 'protected', 'public', 'readonly', 'record', 'ref',
  'required', 'return', 'sealed', 'sizeof', 'stackalloc', 'static', 'struct', 'switch',
  'this', 'throw', 'try', 'typeof', 'unchecked', 'unsafe', 'using', 'var', 'virtual',
  'void', 'volatile', 'when', 'where', 'while', 'with', 'yield',
])

const CS_TYPES = new Set([
  'bool', 'byte', 'char', 'decimal', 'double', 'float', 'int', 'long', 'nint', 'nuint',
  'object', 'sbyte', 'short', 'string', 'uint', 'ulong', 'ushort', 'Task', 'ValueTask',
  'List', 'Dictionary', 'HashSet', 'CancellationToken', 'Guid', 'DateTime', 'TimeSpan',
])

const TS_TYPES = new Set([
  'string', 'number', 'boolean', 'unknown', 'any', 'never', 'object', 'symbol', 'bigint',
  'Promise', 'Record', 'Partial', 'Readonly', 'ReadonlyArray', 'ReadonlySet', 'ReadonlyMap',
  'Array', 'Map', 'Set', 'Date', 'Error', 'HTMLElement', 'ReactNode',
])

const SQL_KEYWORDS = new Set([
  'select', 'from', 'where', 'join', 'inner', 'left', 'right', 'outer', 'on', 'group',
  'by', 'order', 'asc', 'desc', 'limit', 'offset', 'insert', 'into', 'values', 'update',
  'set', 'delete', 'create', 'alter', 'drop', 'table', 'index', 'view', 'trigger', 'begin',
  'commit', 'rollback', 'transaction', 'and', 'or', 'not', 'in', 'is', 'as', 'distinct',
  'having', 'union', 'all', 'case', 'when', 'then', 'else', 'end', 'primary', 'key',
  'foreign', 'references', 'unique', 'constraint', 'default', 'exists', 'if', 'pragma',
])

const BASH_KEYWORDS = new Set([
  'if', 'then', 'else', 'elif', 'fi', 'for', 'in', 'do', 'done', 'while', 'until', 'case',
  'esac', 'function', 'return', 'exit', 'export', 'local', 'readonly', 'set', 'unset',
  'shift', 'trap', 'source',
])

const PS_KEYWORDS = new Set([
  'param', 'function', 'filter', 'begin', 'process', 'end', 'if', 'elseif', 'else', 'switch',
  'for', 'foreach', 'while', 'do', 'until', 'break', 'continue', 'return', 'throw', 'try',
  'catch', 'finally', 'trap', 'class', 'enum', 'using', 'exit',
])

const LITERALS = new Set(['true', 'false', 'null', 'undefined', 'NaN', 'Infinity', '$true', '$false', '$null'])

interface TokenizerState {
  inBlockComment: boolean
  inHtmlComment: boolean
  inPsBlockComment: boolean
}

function scanQuoted(line: string, start: number, quote: string): number {
  let i = start + 1

  while (i < line.length) {
    const ch = line[i]!

    if (ch === '\\' && quote !== '`') {
      i += 2
      continue
    }

    if (ch === '\\' && quote === '`') {
      i += 2
      continue
    }

    if (ch === quote) {
      return i + 1
    }

    i += 1
  }

  return line.length
}

function tokenizeGenericCodeLine(
  line: string,
  language: string,
  state: TokenizerState,
): HighlightedLine {
  const tokens: HighlightToken[] = []
  let i = 0
  const len = line.length

  const isCStyle = language === 'typescript' || language === 'javascript' || language === 'csharp' || language === 'css'
  const isSql = language === 'sql'
  const isBash = language === 'bash'
  const isPs = language === 'powershell'

  while (i < len) {
    if (state.inBlockComment) {
      const end = line.indexOf('*/', i)

      if (end < 0) {
        pushToken(tokens, line.slice(i), 'hljs-comment')
        return tokens
      }

      pushToken(tokens, line.slice(i, end + 2), 'hljs-comment')
      state.inBlockComment = false
      i = end + 2
      continue
    }

    if (state.inPsBlockComment) {
      const end = line.indexOf('#>', i)

      if (end < 0) {
        pushToken(tokens, line.slice(i), 'hljs-comment')
        return tokens
      }

      pushToken(tokens, line.slice(i, end + 2), 'hljs-comment')
      state.inPsBlockComment = false
      i = end + 2
      continue
    }

    const ch = line[i]!
    const next = i + 1 < len ? line[i + 1]! : ''

    if (isCStyle && ch === '/' && next === '/') {
      pushToken(tokens, line.slice(i), 'hljs-comment')
      return tokens
    }

    if ((isCStyle || isSql) && ch === '/' && next === '*') {
      const end = line.indexOf('*/', i + 2)

      if (end < 0) {
        pushToken(tokens, line.slice(i), 'hljs-comment')
        state.inBlockComment = true
        return tokens
      }

      pushToken(tokens, line.slice(i, end + 2), 'hljs-comment')
      i = end + 2
      continue
    }

    if (isSql && ch === '-' && next === '-') {
      pushToken(tokens, line.slice(i), 'hljs-comment')
      return tokens
    }

    if (isPs && ch === '<' && next === '#') {
      const end = line.indexOf('#>', i + 2)

      if (end < 0) {
        pushToken(tokens, line.slice(i), 'hljs-comment')
        state.inPsBlockComment = true
        return tokens
      }

      pushToken(tokens, line.slice(i, end + 2), 'hljs-comment')
      i = end + 2
      continue
    }

    if ((isBash || isPs) && ch === '#') {
      pushToken(tokens, line.slice(i), 'hljs-comment')
      return tokens
    }

    if (ch === '"' || ch === "'" || (ch === '`' && (language === 'typescript' || language === 'javascript' || isBash))) {
      const end = scanQuoted(line, i, ch)
      pushToken(tokens, line.slice(i, end), 'hljs-string')
      i = end
      continue
    }

    if (ch >= '0' && ch <= '9') {
      let j = i + 1

      while (j < len && /[0-9a-fA-FxX._]/.test(line[j]!)) {
        j += 1
      }

      pushToken(tokens, line.slice(i, j), 'hljs-number')
      i = j
      continue
    }

    if (/[A-Za-z_$]/.test(ch)) {
      let j = i + 1

      while (j < len && /[A-Za-z0-9_$-]/.test(line[j]!) && (language === 'css' || line[j] !== '-')) {
        j += 1
      }

      const word = line.slice(i, j)
      let cls: string | null = null

      if (LITERALS.has(word) || (isSql && word.toLowerCase() === 'null')) {
        cls = 'hljs-literal'
      } else if (language === 'typescript' || language === 'javascript') {
        if (TS_JS_KEYWORDS.has(word)) {
          cls = 'hljs-keyword'
        } else if (TS_TYPES.has(word) || /^[A-Z][A-Za-z0-9_]*$/.test(word)) {
          cls = 'hljs-type'
        }
      } else if (language === 'csharp') {
        if (CS_KEYWORDS.has(word)) {
          cls = 'hljs-keyword'
        } else if (CS_TYPES.has(word) || /^[A-Z][A-Za-z0-9_]*$/.test(word)) {
          cls = 'hljs-type'
        }
      } else if (isSql) {
        if (SQL_KEYWORDS.has(word.toLowerCase())) {
          cls = 'hljs-keyword'
        }
      } else if (isBash) {
        if (BASH_KEYWORDS.has(word)) {
          cls = 'hljs-keyword'
        } else if (word.startsWith('$')) {
          cls = 'hljs-variable'
        }
      } else if (isPs) {
        if (PS_KEYWORDS.has(word.toLowerCase())) {
          cls = 'hljs-keyword'
        } else if (word.startsWith('$')) {
          cls = 'hljs-variable'
        }
      } else if (language === 'css') {
        if (line[j] === ':') {
          cls = 'hljs-attr'
        }
      }

      pushToken(tokens, word, cls)
      i = j
      continue
    }

    pushToken(tokens, ch, null)
    i += 1
  }

  return tokens
}

function tokenizeJsonLine(line: string): HighlightedLine {
  const tokens: HighlightToken[] = []
  let i = 0
  const len = line.length

  while (i < len) {
    const ch = line[i]!

    if (ch === '/' && line[i + 1] === '/') {
      pushToken(tokens, line.slice(i), 'hljs-comment')
      return tokens
    }

    if (ch === '"') {
      const end = scanQuoted(line, i, '"')
      const rest = line.slice(end).trimStart()
      const isKey = rest.startsWith(':')
      pushToken(tokens, line.slice(i, end), isKey ? 'hljs-attr' : 'hljs-string')
      i = end
      continue
    }

    if ((ch === '-' && i + 1 < len && line[i + 1]! >= '0' && line[i + 1]! <= '9') || (ch >= '0' && ch <= '9')) {
      let j = i + 1

      while (j < len && /[0-9.eE+-]/.test(line[j]!)) {
        j += 1
      }

      pushToken(tokens, line.slice(i, j), 'hljs-number')
      i = j
      continue
    }

    if (/[a-z]/.test(ch)) {
      let j = i + 1

      while (j < len && /[a-z]/.test(line[j]!)) {
        j += 1
      }

      const word = line.slice(i, j)
      pushToken(tokens, word, LITERALS.has(word) ? 'hljs-literal' : null)
      i = j
      continue
    }

    pushToken(tokens, ch, null)
    i += 1
  }

  return tokens
}

function tokenizeYamlLine(line: string): HighlightedLine {
  const tokens: HighlightToken[] = []
  const trimmed = line.trimStart()

  if (trimmed.startsWith('#')) {
    pushToken(tokens, line, 'hljs-comment')
    return tokens
  }

  const keyMatch = /^(\s*(?:-\s+)?)([A-Za-z0-9_.-]+)(\s*:)(.*)$/.exec(line)

  if (!keyMatch) {
    return tokenizeGenericCodeLine(line, 'bash', {
      inBlockComment: false,
      inHtmlComment: false,
      inPsBlockComment: false,
    })
  }

  pushToken(tokens, keyMatch[1]!, null)
  pushToken(tokens, keyMatch[2]!, 'hljs-attr')
  pushToken(tokens, keyMatch[3]!, null)

  const val = keyMatch[4]!
  const trimmedVal = val.trim()

  if (!trimmedVal) {
    pushToken(tokens, val, null)
    return tokens
  }

  if (trimmedVal.startsWith('#')) {
    pushToken(tokens, val, 'hljs-comment')
  } else if (/^(true|false|null|~)$/i.test(trimmedVal)) {
    pushToken(tokens, val, 'hljs-literal')
  } else if (/^-?\d+(?:\.\d+)?$/.test(trimmedVal)) {
    pushToken(tokens, val, 'hljs-number')
  } else {
    pushToken(tokens, val, 'hljs-string')
  }

  return tokens
}

function tokenizeHtmlLine(line: string, state: TokenizerState): HighlightedLine {
  const tokens: HighlightToken[] = []
  let i = 0
  const len = line.length

  while (i < len) {
    if (state.inHtmlComment) {
      const end = line.indexOf('-->', i)

      if (end < 0) {
        pushToken(tokens, line.slice(i), 'hljs-comment')
        return tokens
      }

      pushToken(tokens, line.slice(i, end + 3), 'hljs-comment')
      state.inHtmlComment = false
      i = end + 3
      continue
    }

    if (line.startsWith('<!--', i)) {
      const end = line.indexOf('-->', i + 4)

      if (end < 0) {
        pushToken(tokens, line.slice(i), 'hljs-comment')
        state.inHtmlComment = true
        return tokens
      }

      pushToken(tokens, line.slice(i, end + 3), 'hljs-comment')
      i = end + 3
      continue
    }

    if (line[i] === '<') {
      const close = line.indexOf('>', i + 1)
      const tagEnd = close >= 0 ? close + 1 : len
      const rawTag = line.slice(i, tagEnd)
      const tagNameMatch = /^(<\/?)([A-Za-z0-9_:-]+)/.exec(rawTag)

      if (tagNameMatch) {
        pushToken(tokens, tagNameMatch[1]!, null)
        pushToken(tokens, tagNameMatch[2]!, 'hljs-keyword')
        let inner = tagNameMatch[0].length

        while (inner < rawTag.length) {
          const c = rawTag[inner]!

          if (c === '"' || c === "'") {
            const endStr = scanQuoted(rawTag, inner, c)
            pushToken(tokens, rawTag.slice(inner, endStr), 'hljs-string')
            inner = endStr
          } else if (/[A-Za-z_-]/.test(c)) {
            let j = inner + 1

            while (j < rawTag.length && /[A-Za-z0-9_:-]/.test(rawTag[j]!)) {
              j += 1
            }

            pushToken(tokens, rawTag.slice(inner, j), 'hljs-attr')
            inner = j
          } else {
            pushToken(tokens, c, null)
            inner += 1
          }
        }
      } else {
        pushToken(tokens, rawTag, null)
      }

      i = tagEnd
      continue
    }

    const nextTag = line.indexOf('<', i)
    const end = nextTag >= 0 ? nextTag : len
    pushToken(tokens, line.slice(i, end), null)
    i = end
  }

  return tokens
}

function tokenizeMarkdownLine(line: string): HighlightedLine {
  const tokens: HighlightToken[] = []

  if (/^\s*#{1,6}\s/.test(line)) {
    pushToken(tokens, line, 'hljs-keyword')
    return tokens
  }

  if (/^\s*```/.test(line)) {
    pushToken(tokens, line, 'hljs-comment')
    return tokens
  }

  let i = 0

  while (i < line.length) {
    if (line[i] === '`') {
      const end = line.indexOf('`', i + 1)

      if (end > i) {
        pushToken(tokens, line.slice(i, end + 1), 'hljs-string')
        i = end + 1
        continue
      }
    }

    pushToken(tokens, line[i]!, null)
    i += 1
  }

  return tokens
}

function tokenizeFallbackLines(lines: readonly string[], language: string): HighlightedLine[] {
  const state: TokenizerState = {
    inBlockComment: false,
    inHtmlComment: false,
    inPsBlockComment: false,
  }

  return lines.map((line) => {
    if (line.length === 0) {
      return []
    }

    if (line.length > HIGHLIGHT_MAX_LINE_LENGTH) {
      return [{ text: line, className: null }]
    }

    if (language === 'json') {
      return tokenizeJsonLine(line)
    }

    if (language === 'yaml') {
      return tokenizeYamlLine(line)
    }

    if (language === 'html' || language === 'xml') {
      return tokenizeHtmlLine(line, state)
    }

    if (language === 'markdown') {
      return tokenizeMarkdownLine(line)
    }

    return tokenizeGenericCodeLine(line, language, state)
  })
}

function hashLines(lines: readonly string[]): string {
  let hash = 2166136261

  for (let i = 0; i < lines.length; i += 1) {
    const line = lines[i]!

    for (let j = 0; j < line.length; j += 1) {
      hash ^= line.charCodeAt(j)
      hash = Math.imul(hash, 16777619)
    }

    hash ^= 10
    hash = Math.imul(hash, 16777619)
  }

  return `${lines.length}:${hash >>> 0}`
}

function plainLines(lines: readonly string[]): HighlightedLine[] {
  return lines.map((text) => (text.length > 0 ? [{ text, className: null }] : []))
}

const NAMED_LANGUAGES = new Set(['csharp', 'java', 'typescript', 'javascript', 'go', 'rust', 'python'])
const UNNAMED_CLASSES = new Set([null, 'hljs-params', 'hljs-function', 'hljs-subst'])
const IDENTIFIER = /[A-Za-z_$][\w$]*/g

/** highlight.js marks a type or a method only where it is declared. An IDE colors every use, so the uses are found by their shape. */
function colorNames(line: HighlightedLine): HighlightedLine {
  if (/^\s*(?:using|namespace|package)$/.test(line.slice(0, line[0]?.text.trim() ? 1 : 2).map((token) => token.text).join(''))) {
    return line
  }

  const out: HighlightToken[] = []
  let afterNew = false

  for (const token of line) {
    if (!UNNAMED_CLASSES.has(token.className)) {
      pushToken(out, token.text, token.className)
      afterNew = token.text === 'new'
      continue
    }

    let end = 0

    for (const match of token.text.matchAll(IDENTIFIER)) {
      const [name] = match
      const before = token.text[match.index - 1]
      const called = /^\s*\(/.test(token.text.slice(match.index + name.length))
      const isType = /^(?:[A-Z][\w$]*[a-z]|[A-Z]$)/.test(name) && before !== '.'
      const className = called && !afterNew ? 'hljs-title function_' : isType ? 'hljs-type' : token.className
      pushToken(out, token.text.slice(end, match.index), token.className)
      pushToken(out, name, className)
      end = match.index + name.length
      afterNew = false
    }

    pushToken(out, token.text.slice(end), token.className)
  }

  return out
}

/**
 * Highlights an array of file lines into CSP-safe `.hljs-*` token spans, backed by a 200-file LRU cache.
 */
export function highlightCodeLines(filePath: string, lines: readonly string[]): readonly HighlightedLine[] {
  if (lines.length === 0) {
    return []
  }

  const language = detectLanguage(filePath)

  if (!language || lines.length > HIGHLIGHT_MAX_LINES_PER_FILE) {
    return plainLines(lines)
  }

  const cacheKey = `${filePath}|${language}|${hashLines(lines)}`
  const cached = highlightCache.get(cacheKey)

  if (cached) {
    return cached
  }

  let result: readonly HighlightedLine[] | null = null
  const hasOversizedLine = lines.some((line) => line.length > HIGHLIGHT_MAX_LINE_LENGTH)
  const activeHighlighter = registeredHighlighter ?? (hasOversizedLine ? null : highlightWithHljs)

  if (activeHighlighter) {
    try {
      const custom = activeHighlighter(lines.join('\n'), language)

      if (typeof custom === 'string') {
        const parsed = parseHljsHtmlToLines(custom)

        if (parsed.length === lines.length) {
          result = activeHighlighter === highlightWithHljs && NAMED_LANGUAGES.has(language) ? parsed.map(colorNames) : parsed
        }
      } else if (Array.isArray(custom) && custom.length === lines.length) {
        result = custom
      }
    } catch {
      // Fall back to built-in zero-dep tokenizer if highlighter throws.
      result = null
    }
  }

  if (!result) {
    result = tokenizeFallbackLines(lines, language)
  }

  highlightCache.set(cacheKey, result)
  return result
}
