import type { FileChange } from './gitApi'

const WORDS: Record<string, string> = {
  A: 'added',
  C: 'copied',
  D: 'deleted',
  M: 'modified',
  R: 'renamed',
  T: 'type changed',
}

/** The status of a changed file in words, for tooltips and screen readers. */
export function statusWord(kind: FileChange['kind'], letter: string): string {
  if (kind === 'conflicted') {
    return 'conflicted'
  }

  return kind === 'untracked' ? 'new' : (WORDS[letter] ?? 'changed')
}

export function statusLetterTone(kind: FileChange['kind'], letter: string): string {
  if (kind === 'conflicted' || letter === 'D') {
    return 'text-danger'
  }

  if (kind === 'untracked') {
    return 'text-running'
  }

  if (letter === 'A') {
    return 'text-success'
  }

  if (letter === 'M' || letter === 'R') {
    return 'text-warning'
  }

  return 'text-muted-foreground'
}
