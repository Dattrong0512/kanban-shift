import type { ChatToolEntry, NormalizedActionKind, ToolRowStatus } from './chatStreamModel'

export interface LineChange {
  added: number
  removed: number
}

const MAX_COMPARED_LINES = 400

const linesOf = (text: string): string[] => (text === '' ? [] : text.replace(/\r?\n$/, '').split(/\r?\n/))
const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value)

/** How many lines an edit adds and removes. Long texts are compared only by their equal start and end. */
export function compareLines(before: string, after: string): LineChange {
  let a = linesOf(before)
  let b = linesOf(after)
  let start = 0

  while (start < a.length && start < b.length && a[start] === b[start]) {
    start += 1
  }

  let end = 0

  while (end < a.length - start && end < b.length - start && a[a.length - 1 - end] === b[b.length - 1 - end]) {
    end += 1
  }

  a = a.slice(start, a.length - end)
  b = b.slice(start, b.length - end)

  if (a.length > MAX_COMPARED_LINES || b.length > MAX_COMPARED_LINES) {
    return { added: b.length, removed: a.length }
  }

  // The longest common subsequence: those lines stay.
  let row = new Array<number>(b.length + 1).fill(0)

  for (const line of a) {
    const next = [0]

    for (let j = 0; j < b.length; j++) {
      next.push(line === b[j] ? row[j]! + 1 : Math.max(row[j + 1]!, next[j]!))
    }

    row = next
  }

  const same = row[b.length]!
  return { added: b.length - same, removed: a.length - same }
}

/** One file of a Codex file change. New and deleted files come as plain text, the others as a unified diff. */
function patchLines(change: Record<string, unknown>): LineChange | null {
  if (typeof change.diff !== 'string') {
    return null
  }

  const kind = isRecord(change.kind) ? change.kind.type : change.kind
  const lines = linesOf(change.diff)

  if (!lines.some((line) => line.startsWith('@@'))) {
    return kind === 'add' ? { added: lines.length, removed: 0 } : kind === 'delete' ? { added: 0, removed: lines.length } : null
  }

  return {
    added: lines.filter((line) => line.startsWith('+') && !line.startsWith('+++')).length,
    removed: lines.filter((line) => line.startsWith('-') && !line.startsWith('---')).length,
  }
}

function sum(changes: ReadonlyArray<LineChange | null>): LineChange | null {
  const known = changes.filter((change) => change !== null)
  return known.length === 0
    ? null
    : { added: known.reduce((n, c) => n + c.added, 0), removed: known.reduce((n, c) => n + c.removed, 0) }
}

/** The lines that a tool call changed, as far as its input tells. Null when it changed nothing or does not say. */
export function linesChanged({ actionType, input, status }: ChatToolEntry): LineChange | null {
  if (actionType.kind !== 'fileEdit' || status === 'error' || !isRecord(input)) {
    return null
  }

  if (Array.isArray(input.changes)) {
    return sum(input.changes.filter(isRecord).map(patchLines))
  }

  const edits = Array.isArray(input.edits) ? input.edits.filter(isRecord) : [input]
  return sum(
    edits.map((edit) => {
      if (typeof edit.old_string === 'string' && typeof edit.new_string === 'string') {
        return compareLines(edit.old_string, edit.new_string)
      }

      return typeof edit.content === 'string' ? { added: linesOf(edit.content).length, removed: 0 } : null
    }),
  )
}

export function totalLines(items: readonly ChatToolEntry[]): LineChange | null {
  return sum(items.map(linesChanged))
}

const fileName = (path: string): string => path.split(/[\\/]/).pop() || path

/** The files that a tool call names. */
function filesOf({ actionType, input }: ChatToolEntry): string[] {
  if (isRecord(input) && Array.isArray(input.changes)) {
    return input.changes.filter(isRecord).flatMap((change) => (typeof change.path === 'string' ? [change.path] : []))
  }

  return actionType.path ? [actionType.path] : []
}

function files(items: readonly ChatToolEntry[]): string {
  const paths = [...new Set(items.flatMap(filesOf))]
  const count = Math.max(paths.length, 1)
  return paths.length === 1 ? fileName(paths[0]!) : paths.length === 0 && items.length > 1 ? `${items.length} files` : `${count} ${count === 1 ? 'file' : 'files'}`
}

const times = (count: number, one: string, many: string): string => `${count} ${count === 1 ? one : many}`

const PHRASES: Array<{ kinds: NormalizedActionKind[]; done: (items: readonly ChatToolEntry[]) => string }> = [
  { kinds: ['fileEdit'], done: (items) => `edited ${files(items)}` },
  { kinds: ['fileRead'], done: (items) => `read ${files(items)}` },
  { kinds: ['search'], done: (items) => `searched ${times(items.length, 'time', 'times')}` },
  { kinds: ['commandRun'], done: (items) => `ran ${times(items.length, 'command', 'commands')}` },
  { kinds: ['webFetch'], done: (items) => `opened ${times(items.length, 'page', 'pages')}` },
  { kinds: ['todoManagement'], done: () => 'updated its to-do list' },
  { kinds: ['mcpTool', 'other'], done: (items) => `used ${times(items.length, 'tool', 'tools')}` },
]

/** What several tool calls did, in one line: "Edited readme.mjs, ran 7 commands". */
export function describeActivity(items: readonly ChatToolEntry[]): string {
  const parts = PHRASES.flatMap(({ kinds, done }) => {
    const matching = items.filter((item) => kinds.includes(item.actionType.kind))
    return matching.length > 0 ? [done(matching)] : []
  })
  const text = parts.join(', ')
  return text.charAt(0).toUpperCase() + text.slice(1)
}

const NOW: Record<NormalizedActionKind, string> = {
  fileEdit: 'Editing',
  fileRead: 'Reading',
  search: 'Searching',
  commandRun: 'Running',
  webFetch: 'Opening',
  todoManagement: 'Updating its to-do list',
  mcpTool: 'Using',
  other: 'Using',
}

/** What a running tool call does right now: "Running npm test". */
export function describeRunning(entry: ChatToolEntry): string {
  const { kind, command, query } = entry.actionType
  const [file] = filesOf(entry)
  const target = kind === 'commandRun' ? command : kind === 'search' ? query : file ? fileName(file) : kind === 'mcpTool' || kind === 'other' ? entry.name : null
  return [NOW[kind], target].filter(Boolean).join(' ')
}

/** A failed call in the middle did not stop the agent, so only the last one counts. */
export function activityStatus(items: readonly ChatToolEntry[]): ToolRowStatus {
  return items.some((item) => item.status === 'running') ? 'running' : (items[items.length - 1]?.status ?? 'completed')
}
