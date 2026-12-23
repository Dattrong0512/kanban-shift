import { highlightCodeLines, type HighlightedLine } from './diffHighlight'

export interface HighlightRequest {
  id: number
  path: string
  lines: readonly string[]
}

export interface HighlightResponse {
  id: number
  lines: readonly HighlightedLine[]
}

self.addEventListener('message', (event: MessageEvent<HighlightRequest>) => {
  const { id, path, lines } = event.data
  self.postMessage({ id, lines: highlightCodeLines(path, lines) } satisfies HighlightResponse)
})
