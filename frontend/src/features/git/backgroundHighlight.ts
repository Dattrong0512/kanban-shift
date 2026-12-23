import { HIGHLIGHT_MAX_LINES_PER_FILE, highlightCodeLines, type HighlightedLine } from './diffHighlight'
import type { HighlightRequest, HighlightResponse } from './highlightWorker'

/** Shorter files are colored at once. That takes about one frame, and the text never changes its look. */
export const BACKGROUND_HIGHLIGHT_MIN_LINES = 250

let worker: Worker | null = null
let failed = false
let lastId = 0
const waiting = new Map<number, { request: HighlightRequest; resolve: (lines: readonly HighlightedLine[]) => void }>()

function colorHere(request: HighlightRequest): readonly HighlightedLine[] {
  return highlightCodeLines(request.path, request.lines)
}

function getWorker(): Worker | null {
  if (worker || failed || typeof Worker === 'undefined') {
    return worker
  }

  try {
    worker = new Worker(new URL('./highlightWorker.ts', import.meta.url), { type: 'module' })
  } catch {
    failed = true
    return null
  }

  worker.addEventListener('message', (event: MessageEvent<HighlightResponse>) => {
    waiting.get(event.data.id)?.resolve(event.data.lines)
    waiting.delete(event.data.id)
  })
  worker.addEventListener('error', () => {
    // Without the worker the colors are computed here, only slower.
    failed = true
    worker?.terminate()
    worker = null

    for (const { request, resolve } of waiting.values()) {
      resolve(colorHere(request))
    }

    waiting.clear()
  })
  return worker
}

/** True when coloring these lines would hold up the page. Files over the limit are not colored at all. */
export function highlightsInBackground(lines: readonly string[]): boolean {
  return (
    typeof Worker !== 'undefined' &&
    !failed &&
    lines.length >= BACKGROUND_HIGHLIGHT_MIN_LINES &&
    lines.length <= HIGHLIGHT_MAX_LINES_PER_FILE
  )
}

/** Colors a long file away from the page's own thread. */
export function highlightInBackground(path: string, lines: readonly string[]): Promise<readonly HighlightedLine[]> {
  const target = getWorker()
  lastId += 1
  const request: HighlightRequest = { id: lastId, path, lines }

  if (!target) {
    return Promise.resolve(colorHere(request))
  }

  return new Promise((resolve) => {
    waiting.set(request.id, { request, resolve })
    target.postMessage(request)
  })
}
