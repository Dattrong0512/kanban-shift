import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { Realtime, type EventEnvelope } from '../../lib/realtime'
import {
  DIFF_VIEW_PREFS_STORAGE_KEY,
  MAX_CACHED_TICKET_DIFF_ENTRIES,
  flushDiffStoreUpdates,
  getCachedDiffTicketCount,
  getDiffViewPrefs,
  loadTicketChanges,
  refreshTicketChangesForPaths,
  resetDiffStore,
  resetDiffViewPrefs,
  setDiffViewMode,
  setDiffWrapText,
  setTicketChangesSnapshot,
  useActiveFileInView,
  useWorkspaceChanges,
  useWorkspaceDiffStats,
} from './diffStore'
import { type WorkspaceChangesDto } from './gitApi'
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
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('diffStore & ticket-scoped GitChanged incremental refresh', () => {
  it('persists view preferences (mode, wrapText) to localStorage with wrapText defaulting true', () => {
    resetDiffViewPrefs()
    expect(getDiffViewPrefs()).toEqual({
      mode: 'split',
      wrapText: true,
      oneFile: false,
    })

    setDiffViewMode('unified')
    setDiffWrapText(false)

    expect(getDiffViewPrefs()).toEqual({
      mode: 'unified',
      wrapText: false,
      oneFile: false,
    })
    expect(JSON.parse(window.localStorage.getItem(DIFF_VIEW_PREFS_STORAGE_KEY) ?? '{}')).toEqual({
      mode: 'unified',
      wrapText: false,
      oneFile: false,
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
    })
    const files = [file('extras/', 'nestedRepository', 0), file('notes.txt', 'file', 2)]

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

  it('keeps the newest content of a file when answers arrive out of order', async () => {
    const snapshot = (text: string): WorkspaceChangesDto => ({
      mode: 'current',
      baseRef: 'HEAD',
      mergeBaseSha: null,
      headSha: 'abc1234',
      generation: 1,
      totalFiles: 1,
      totalAdditions: 1,
      totalDeletions: 0,
      contentBudgetBytes: 1024,
      contentUsedBytes: 0,
      files: [
        {
          path: 'a.txt',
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
          oldContent: '',
          newContent: text,
        },
      ],
    })
    const answers: ((text: string) => void)[] = []
    let saved: string | null = 'saved'
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) =>
        saved !== null && url.includes('paths=')
          ? Promise.resolve(json(snapshot(saved)))
          : new Promise<Response>((resolve) => answers.push((text) => resolve(json(snapshot(text))))),
      ),
    )
    const answered = (count: number) => waitFor(() => expect(answers).toHaveLength(count))
    const shown = () => {
      flushDiffStoreUpdates('t-order')
      return result.current.files[0]?.newContent
    }
    setTicketChangesSnapshot('t-order', snapshot('old'), { immediate: true })
    const { result } = renderHook(() => useWorkspaceChanges('t-order'))
    act(() => void loadTicketChanges('t-order', { silent: true }))
    await answered(1)

    // The file is saved while everything is being read: that answer still has the old text.
    await act(async () => {
      void refreshTicketChangesForPaths('t-order', ['a.txt'])
      await new Promise((resolve) => setTimeout(resolve, 20))
      answers[0]!('old')
      await new Promise((resolve) => setTimeout(resolve, 50))
    })
    expect(shown()).toBe('saved')
    saved = null

    // Two reads of one file, the older one answers last.
    await act(async () => {
      void refreshTicketChangesForPaths('t-order', ['a.txt'])
      await Promise.resolve()
      void refreshTicketChangesForPaths('t-order', ['a.txt'])
    })
    await answered(3)
    await act(async () => {
      answers[2]!('newest')
    })
    await waitFor(() => expect(shown()).toBe('newest'))
    await act(async () => {
      answers[1]!('older')
      await new Promise((resolve) => setTimeout(resolve, 50))
    })
    expect(shown()).toBe('newest')
  })
})
