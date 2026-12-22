import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { Realtime, type EventEnvelope } from '../../lib/realtime'
import {
  CORE_HIGHLIGHT_LANGUAGES,
  LruCache,
  clearHighlightCache,
  detectLanguage,
  getHighlightCacheSize,
  highlightCodeLines,
  parseHljsHtmlToLines,
  registerSyntaxHighlighter,
} from './diffHighlight'
import {
  DIFF_VIEW_PREFS_STORAGE_KEY,
  MAX_CACHED_TICKET_DIFF_ENTRIES,
  flushDiffStoreUpdates,
  getCachedDiffTicketCount,
  getDiffViewPrefs,
  loadTicketChanges,
  resetDiffStore,
  resetDiffViewPrefs,
  setDiffIgnoreWhitespace,
  setDiffViewMode,
  setDiffWrapText,
  setTicketChangesSnapshot,
  useActiveFileInView,
  useWorkspaceChanges,
  useWorkspaceDiffStats,
} from './diffStore'
import { getTicketChanges, type WorkspaceChangesDto } from './gitApi'
import { useGitStatus } from './useGitStatus'

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

function createFakeRealtime() {
  let eventsHandler: ((batch: EventEnvelope[]) => void) | null = null
  const invokes: { method: string; args: unknown[] }[] = []
  const connection = {
    state: 'Connected',
    on: (name: string, fn: (batch: EventEnvelope[]) => void) => {
      if (name === 'events') {
        eventsHandler = fn
      }
    },
    onreconnecting: () => undefined,
    onreconnected: () => undefined,
    onclose: () => undefined,
    start: () => Promise.resolve(),
    stop: () => Promise.resolve(),
    invoke: (method: string, ...args: unknown[]) => {
      invokes.push({ method, args })
      return Promise.resolve()
    },
  }
  const rt = new Realtime('/hubs/app', connection as never)
  return {
    rt,
    invokes,
    emit: (batch: EventEnvelope[]) => {
      eventsHandler?.(batch)
    },
  }
}

afterEach(() => {
  cleanup()
  resetDiffStore()
  resetDiffViewPrefs()
  registerSyntaxHighlighter(null)
  clearHighlightCache()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('diffHighlight', () => {
  it('tokenizes TS/CS/JSON/SQL/PS1/YAML/MD into CSP-safe hljs-* spans and caches via LRU', () => {
    const ts = highlightCodeLines('src/app.ts', ['const flag: boolean = true // comment', 'const n = 42'])
    expect(ts[0]!.some((t) => t.className === 'hljs-keyword' && t.text === 'const')).toBe(true)
    expect(ts[0]!.some((t) => t.className === 'hljs-literal' && t.text === 'true')).toBe(true)
    expect(ts[0]!.some((t) => t.className === 'hljs-comment')).toBe(true)
    expect(ts[1]!.some((t) => t.className === 'hljs-number' && t.text === '42')).toBe(true)

    const cs = highlightCodeLines('Program.cs', ['public sealed record Item(string Name);'])
    expect(cs[0]!.some((t) => t.className === 'hljs-keyword' && t.text === 'public')).toBe(true)
    expect(
      cs[0]!.some((t) => (t.className === 'hljs-built_in' || t.className === 'hljs-type') && t.text === 'string'),
    ).toBe(true)

    const sql = highlightCodeLines('0001_init.sql', ['SELECT id FROM tickets WHERE active = 1 -- filter'])
    expect(sql[0]!.some((t) => t.className === 'hljs-keyword' && t.text === 'SELECT')).toBe(true)
    expect(sql[0]!.some((t) => t.className === 'hljs-comment')).toBe(true)

    const cached = highlightCodeLines('src/app.ts', ['const flag: boolean = true // comment', 'const n = 42'])
    expect(cached).toBe(ts)
    expect(getHighlightCacheSize()).toBe(3)
  })

  it('supports registerSyntaxHighlighter and safely parses highlight.js HTML without DOM injection', () => {
    registerSyntaxHighlighter(() => '<span class="hljs-keyword">const</span> x = &lt;T&gt; &amp; <span class="bad-class">1</span>')
    const lines = highlightCodeLines('a.ts', ['const x = <T> & 1'])
    expect(lines[0]).toEqual([
      { text: 'const', className: 'hljs-keyword' },
      { text: ' x = <T> & 1', className: null },
    ])

    const multi = parseHljsHtmlToLines('<span class="hljs-comment">/* line 1\nline 2 */</span>')
    expect(multi).toEqual([
      [{ text: '/* line 1', className: 'hljs-comment' }],
      [{ text: 'line 2 */', className: 'hljs-comment' }],
    ])

    const subScope = parseHljsHtmlToLines('<span class="hljs-title function_">greet</span>(<span class="bad">x</span>)')
    expect(subScope[0]).toEqual([
      { text: 'greet', className: 'hljs-title function_' },
      { text: '(x)', className: null },
    ])
  })

  it('registers all 16 highlight.js core languages emitting only CSP-safe .hljs-* spans', () => {
    expect(CORE_HIGHLIGHT_LANGUAGES).toHaveLength(16)

    const samples: ReadonlyArray<[string, string, string]> = [
      ['app.ts', 'typescript', 'export const answer: number = 42'],
      ['app.js', 'javascript', 'function add(a, b) { return a + b }'],
      ['Program.cs', 'csharp', 'public sealed class Worker { }'],
      ['config.json', 'json', '{"enabled": true, "count": 3}'],
      ['theme.css', 'css', '.card { color: #ffffff; }'],
      ['index.html', 'xml', '<div class="box">Hello</div>'],
      ['build.sh', 'bash', 'if [ -f "app" ]; then echo "ok"; fi'],
      ['run.ps1', 'powershell', 'param($Name) Write-Host $Name'],
      ['schema.sql', 'sql', 'SELECT id FROM tickets WHERE active = 1'],
      ['ci.yml', 'yaml', 'name: build'],
      ['README.md', 'markdown', '# KanbanShift'],
      ['script.py', 'python', 'def greet(name: str) -> None:'],
      ['main.go', 'go', 'func main() { return }'],
      ['lib.rs', 'rust', 'pub fn compute(x: i32) -> i32 { x }'],
      ['Main.java', 'java', 'public class Main { public static void main(String[] args) {} }'],
      ['Dockerfile', 'dockerfile', 'FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build'],
    ]

    for (const [filePath, expectedLang, line] of samples) {
      expect(detectLanguage(filePath)).toBe(expectedLang)
      const tokens = highlightCodeLines(filePath, [line])[0] ?? []
      expect(
        tokens.some((token) => token.className !== null && token.className.startsWith('hljs-')),
        `Expected highlight.js token for ${filePath} (${expectedLang})`,
      ).toBe(true)

      for (const token of tokens) {
        if (token.className !== null) {
          expect(token.className).toMatch(/^hljs-[a-z0-9_-]+(?:\s+(?:hljs-[a-z0-9_-]+|[a-z][a-z0-9]*__?))*$/i)
        }
      }
    }
  })

  it('evicts least-recently-used entries in LruCache', () => {
    const cache = new LruCache<string, number>(2)
    cache.set('a', 1)
    cache.set('b', 2)
    expect(cache.get('a')).toBe(1)
    cache.set('c', 3)
    expect(cache.get('b')).toBeUndefined()
    expect(cache.get('a')).toBe(1)
    expect(cache.get('c')).toBe(3)
  })
})

describe('getTicketChanges fallback', () => {
  it('falls back to legacy getTicketDiff + getTicketFileDiff when /git/changes returns 404', async () => {
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        calls.push(url)

        if (url.includes('/git/changes')) {
          return json({ error: 'Not found' }, 404)
        }

        if (url.includes('/git/diff?')) {
          return json({
            mode: 'current',
            baseRef: 'HEAD',
            mergeBase: null,
            files: [{ path: 'src/a.ts', oldPath: null, status: 'M', additions: 3, deletions: 1, binary: false }],
            untracked: ['src/new.ts'],
          })
        }

        if (url.includes('/git/status')) {
          return json({
            branch: 'feat/test',
            detached: false,
            headSha: 'abc1234',
            upstream: null,
            ahead: 0,
            behind: 0,
            hasCommits: true,
            files: [{ path: 'src/a.ts', originalPath: null, indexStatus: 'M', worktreeStatus: '.', kind: 'staged' }],
            lastFetchedAt: null,
            hasTrackedChanges: true,
            isClean: false,
          })
        }

        if (url.includes('/workflow/diff?')) {
          const parsed = new URL(url, 'http://localhost')
          const p = parsed.searchParams.get('path') ?? ''
          return json({
            path: p,
            oldPath: null,
            binary: false,
            tooLarge: false,
            untracked: p === 'src/new.ts',
            patch: `@@ -0,0 +1,2 @@\n+line1\n+line2\n`,
            lines: 3,
          })
        }

        return json({}, 404)
      }),
    )

    const result = await getTicketChanges('t1', { mode: 'current' })
    expect(calls.some((u) => u.includes('/api/tickets/t1/workflow/git/changes?mode=current'))).toBe(true)
    expect(result.files).toHaveLength(2)
    expect(result.files[0]).toMatchObject({ path: 'src/a.ts', status: 'modified', staged: true, additions: 3, deletions: 1 })
    expect(result.files[1]).toMatchObject({ path: 'src/new.ts', status: 'untracked', untracked: true, additions: 2, deletions: 0 })
  })
})

describe('diffStore & ticket-scoped GitChanged incremental refresh', () => {
  it('persists view preferences (mode, wrapText, ignoreWhitespace) to localStorage with wrapText defaulting true', () => {
    resetDiffViewPrefs()
    expect(getDiffViewPrefs()).toEqual({
      mode: 'split',
      wrapText: true,
      ignoreWhitespace: true,
    })

    setDiffViewMode('unified')
    setDiffWrapText(false)
    setDiffIgnoreWhitespace(false)

    expect(getDiffViewPrefs()).toEqual({
      mode: 'unified',
      wrapText: false,
      ignoreWhitespace: false,
    })
    expect(JSON.parse(window.localStorage.getItem(DIFF_VIEW_PREFS_STORAGE_KEY) ?? '{}')).toEqual({
      mode: 'unified',
      wrapText: false,
      ignoreWhitespace: false,
    })
  })

  it('caps per-ticket diffStore entries via LRU eviction (max 8 tickets)', () => {
    resetDiffStore()

    for (let i = 1; i <= MAX_CACHED_TICKET_DIFF_ENTRIES + 4; i += 1) {
      setTicketChangesSnapshot(
        `t-lru-${i}`,
        {
          mode: 'current',
          baseRef: 'HEAD',
          mergeBaseSha: null,
          headSha: `sha-${i}`,
          generation: 1,
          totalFiles: 0,
          totalAdditions: 0,
          totalDeletions: 0,
          contentBudgetBytes: 1024,
          contentUsedBytes: 0,
          files: [],
        },
        { immediate: true },
      )
    }

    expect(getCachedDiffTicketCount()).toBe(MAX_CACHED_TICKET_DIFF_ENTRIES)
  })

  it('does not abort shared gitStatus request when only one of two useGitStatus subscribers unmounts', async () => {
    let aborted = false
    let resolveStatus!: (res: Response) => void

    vi.stubGlobal(
      'fetch',
      vi.fn((_input: RequestInfo | URL, init?: RequestInit) => {
        init?.signal?.addEventListener('abort', () => {
          aborted = true
        })
        return new Promise<Response>((resolve) => {
          resolveStatus = resolve
        })
      }),
    )

    const h1 = renderHook(() => useGitStatus('p-refcount', null, 't-refcount'))
    const h2 = renderHook(() => useGitStatus('p-refcount', null, 't-refcount'))

    h1.unmount()
    expect(aborted).toBe(false)

    resolveStatus(
      json({
        branch: 'feat/refcount',
        detached: false,
        headSha: 'abc',
        upstream: null,
        ahead: 0,
        behind: 0,
        hasCommits: true,
        files: [],
        lastFetchedAt: null,
        hasTrackedChanges: false,
        isClean: true,
      }),
    )

    await waitFor(() => expect(h2.result.current.status?.branch).toBe('feat/refcount'))
    h2.unmount()
  })

  it('triggers incremental ?paths=... refresh when ticket-scoped GitChanged carries payload.ticketId and paths', async () => {
    const requestedUrls: string[] = []
    const baseSnapshot: WorkspaceChangesDto = {
      mode: 'current',
      baseRef: 'HEAD',
      mergeBaseSha: null,
      headSha: 'aaa111',
      generation: 1,
      totalFiles: 2,
      totalAdditions: 2,
      totalDeletions: 0,
      contentBudgetBytes: 8 * 1024 * 1024,
      contentUsedBytes: 100,
      files: [
        {
          path: 'src/a.ts',
          oldPath: null,
          status: 'modified',
          kind: 'file',
          untracked: false,
          staged: false,
          unstaged: true,
          binary: false,
          tooLarge: false,
          contentOmitted: false,
          additions: 1,
          deletions: 0,
          oldContent: 'a\n',
          newContent: 'a1\n',
          patch: null,
        },
        {
          path: 'src/b.ts',
          oldPath: null,
          status: 'modified',
          kind: 'file',
          untracked: false,
          staged: false,
          unstaged: true,
          binary: false,
          tooLarge: false,
          contentOmitted: false,
          additions: 1,
          deletions: 0,
          oldContent: 'b\n',
          newContent: 'b1\n',
          patch: null,
        },
      ],
    }

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        requestedUrls.push(url)

        if (url.endsWith('/git/status')) {
          return json({
            branch: 'feat/x',
            detached: false,
            headSha: 'aaa111',
            upstream: null,
            ahead: 0,
            behind: 0,
            hasCommits: true,
            files: [],
            lastFetchedAt: null,
            hasTrackedChanges: true,
            isClean: false,
          })
        }

        if (url.includes('/git/changes') && url.includes('paths=src%2Fb.ts')) {
          return json({
            ...baseSnapshot,
            generation: 2,
            totalFiles: 1,
            totalAdditions: 5,
            files: [
              {
                ...baseSnapshot.files[1]!,
                additions: 5,
                newContent: 'b2\n',
              },
            ],
          })
        }

        if (url.includes('/git/changes')) {
          return json(baseSnapshot)
        }

        return json({})
      }),
    )

    const fake = createFakeRealtime()
    const { result } = renderHook(() => {
      useGitStatus('p1', fake.rt, 't1')
      const changes = useWorkspaceChanges('t1')
      const stats = useWorkspaceDiffStats('t1')
      const active = useActiveFileInView('t1')
      return { changes, stats, active }
    })

    expect(fake.invokes).toContainEqual({ method: 'SubscribeTicket', args: ['t1'] })

    await act(async () => {
      await loadTicketChanges('t1')
      flushDiffStoreUpdates('t1')
    })

    expect(result.current.stats).toEqual({ filesChanged: 2, linesAdded: 2, linesRemoved: 0 })
    expect(result.current.active).toBe('src/a.ts')

    // Event for another ticket must be ignored.
    await act(async () => {
      fake.emit([
        {
          id: 'e-other',
          type: 'GitChanged',
          at: Date.now(),
          projectId: 'p1',
          ticketId: 't-other',
          payload: { projectId: 'p1', ticketId: 't-other', paths: ['src/b.ts'] },
        },
      ])
      await Promise.resolve()
    })
    expect(requestedUrls.filter((u) => u.includes('paths=src%2Fb.ts'))).toHaveLength(0)

    // Matching ticket-scoped event triggers incremental ?paths=src%2Fb.ts refresh and merges into store.
    await act(async () => {
      fake.emit([
        {
          id: 'e-match',
          type: 'GitChanged',
          at: Date.now(),
          projectId: 'p1',
          ticketId: 't1',
          payload: { projectId: 'p1', ticketId: 't1', paths: ['src/b.ts'] },
        },
      ])
      await Promise.resolve()
    })

    await waitFor(() => {
      expect(requestedUrls.some((u) => u.includes('/git/changes') && u.includes('paths=src%2Fb.ts'))).toBe(true)
    })

    act(() => {
      flushDiffStoreUpdates('t1')
    })

    await waitFor(() => {
      expect(result.current.stats).toEqual({ filesChanged: 2, linesAdded: 6, linesRemoved: 0 })
    })
    expect(result.current.changes.files.find((f) => f.path === 'src/b.ts')?.newContent).toBe('b2\n')
  })

  it('does not count a nested repository as a changed file', () => {
    const file = (path: string, kind: 'file' | 'nestedRepository', additions: number) => ({
      path,
      oldPath: null,
      status: 'added' as const,
      kind,
      untracked: true,
      staged: false,
      unstaged: true,
      binary: false,
      tooLarge: false,
      contentOmitted: false,
      additions,
      deletions: 0,
      oldContent: null,
      newContent: null,
      patch: null,
    })
    const files = [file('gstack/', 'nestedRepository', 0), file('notes.txt', 'file', 2)]

    setTicketChangesSnapshot('t-nested', {
      mode: 'current',
      baseRef: 'HEAD',
      mergeBaseSha: null,
      headSha: 'abc1234',
      generation: 1,
      totalFiles: files.length,
      totalAdditions: 2,
      totalDeletions: 0,
      contentBudgetBytes: 1024,
      contentUsedBytes: 0,
      files,
    }, { immediate: true })

    const { result } = renderHook(() => useWorkspaceDiffStats('t-nested'))
    expect(result.current).toEqual({ filesChanged: 1, linesAdded: 2, linesRemoved: 0, nestedRepositories: 1 })
  })
})
