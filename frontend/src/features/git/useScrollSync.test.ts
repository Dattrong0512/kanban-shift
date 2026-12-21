import { act, renderHook } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  DIFF_OBSERVER_ROOT_MARGIN,
  SYNC_COOLDOWN_MS,
  USER_SCROLL_IDLE_MS,
  createScrollSyncController,
  useScrollSync,
} from './useScrollSync'

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

describe('createScrollSyncController', () => {
  it('transitions through idle -> programmatic-scroll -> sync-cooldown (200ms) -> idle while suppressing echo loops', () => {
    vi.useFakeTimers()
    const onActive = vi.fn()
    const ordered = ['src/a.ts', 'src/b.ts', 'src/c.ts']
    const controller = createScrollSyncController({
      getOrderedPaths: () => ordered,
      onActiveFileChange: onActive,
    })

    expect(controller.getPhase()).toBe('idle')

    controller.beginProgrammaticScroll('src/c.ts')
    expect(controller.getPhase()).toBe('programmatic-scroll')
    expect(onActive).toHaveBeenCalledTimes(1)
    expect(onActive).toHaveBeenLastCalledWith('src/c.ts')

    // Observer firing during programmatic scroll must be ignored (no echo back to src/a.ts).
    controller.handleIntersections([{ path: 'src/a.ts', isIntersecting: true, top: 0 }])
    expect(onActive).toHaveBeenCalledTimes(1)

    // Completing programmatic scroll enters sync-cooldown for 200ms.
    controller.finishProgrammaticScroll()
    expect(controller.getPhase()).toBe('sync-cooldown')

    // Observer firing during cooldown must STILL be ignored.
    controller.handleIntersections([{ path: 'src/b.ts', isIntersecting: true, top: 10 }])
    expect(onActive).toHaveBeenCalledTimes(1)

    vi.advanceTimersByTime(SYNC_COOLDOWN_MS - 1)
    expect(controller.getPhase()).toBe('sync-cooldown')

    vi.advanceTimersByTime(1)
    expect(controller.getPhase()).toBe('idle')

    // Once idle, observer updates take effect cleanly as src/a.ts leaves and src/b.ts enters.
    controller.handleIntersections([
      { path: 'src/a.ts', isIntersecting: false, top: -120 },
      { path: 'src/b.ts', isIntersecting: true, top: 0 },
    ])
    expect(onActive).toHaveBeenCalledTimes(2)
    expect(onActive).toHaveBeenLastCalledWith('src/b.ts')
  })

  it('tracks user-scrolling for 300ms and reports topmost intersecting file', () => {
    vi.useFakeTimers()
    const onActive = vi.fn()
    const ordered = ['src/a.ts', 'src/b.ts', 'src/c.ts']
    const controller = createScrollSyncController({
      getOrderedPaths: () => ordered,
      onActiveFileChange: onActive,
    })

    controller.handleUserScroll()
    expect(controller.getPhase()).toBe('user-scrolling')

    controller.handleIntersections([
      { path: 'src/c.ts', isIntersecting: true, top: 120 },
      { path: 'src/b.ts', isIntersecting: true, top: 20 },
    ])
    expect(onActive).toHaveBeenCalledWith('src/b.ts')

    vi.advanceTimersByTime(USER_SCROLL_IDLE_MS - 1)
    expect(controller.getPhase()).toBe('user-scrolling')

    vi.advanceTimersByTime(1)
    expect(controller.getPhase()).toBe('idle')
  })
})

describe('useScrollSync hook', () => {
  it('creates an IntersectionObserver with rootMargin 0px 0px -85% 0px and syncs active file', () => {
    vi.useFakeTimers()
    let capturedCallback: IntersectionObserverCallback | null = null
    let capturedInit: IntersectionObserverInit | undefined
    const observed = new Set<Element>()
    const disconnect = vi.fn()

    class MockIntersectionObserver implements IntersectionObserver {
      readonly root: Element | Document | null
      readonly rootMargin: string
      readonly scrollMargin: string = '0px'
      readonly thresholds: ReadonlyArray<number>

      constructor(cb: IntersectionObserverCallback, init?: IntersectionObserverInit) {
        capturedCallback = cb
        capturedInit = init
        this.root = init?.root ?? null
        this.rootMargin = init?.rootMargin ?? ''
        this.thresholds = [0]
      }

      observe(target: Element) {
        observed.add(target)
      }

      unobserve(target: Element) {
        observed.delete(target)
      }

      disconnect() {
        observed.clear()
        disconnect()
      }

      takeRecords(): IntersectionObserverEntry[] {
        return []
      }
    }

    vi.stubGlobal('IntersectionObserver', MockIntersectionObserver)

    const container = document.createElement('div')
    const elA = document.createElement('div')
    const elB = document.createElement('div')
    const onActive = vi.fn()

    const { result, unmount } = renderHook(() =>
      useScrollSync({
        containerRef: { current: container },
        orderedPaths: ['src/a.ts', 'src/b.ts'],
        onActiveFileChange: onActive,
      }),
    )

    expect(capturedInit?.root).toBe(container)
    expect(capturedInit?.rootMargin).toBe(DIFF_OBSERVER_ROOT_MARGIN)

    act(() => {
      result.current.registerFileElement('src/a.ts', elA)
      result.current.registerFileElement('src/b.ts', elB)
    })
    expect(observed.has(elA)).toBe(true)
    expect(observed.has(elB)).toBe(true)

    act(() => {
      capturedCallback?.(
        [
          {
            target: elB,
            isIntersecting: true,
            boundingClientRect: { top: 15 } as DOMRectReadOnly,
          } as unknown as IntersectionObserverEntry,
        ],
        {} as IntersectionObserver,
      )
    })
    expect(onActive).toHaveBeenCalledWith('src/b.ts')

    unmount()
    expect(disconnect).toHaveBeenCalledOnce()
  })
})
