import { useCallback, useEffect, useRef, type RefObject } from 'react'

export type ScrollSyncPhase =
  | 'idle'
  | 'programmatic-scroll'
  | 'user-scrolling'
  | 'sync-cooldown'

export const USER_SCROLL_IDLE_MS = 300
export const SYNC_COOLDOWN_MS = 200
export const PROGRAMMATIC_SETTLE_MS = 300
export const DIFF_OBSERVER_ROOT_MARGIN = '0px 0px -85% 0px'

export interface ScrollSyncControllerOptions {
  getOrderedPaths: () => readonly string[]
  onActiveFileChange: (path: string | null) => void
  setTimeoutFn?: typeof globalThis.setTimeout
  clearTimeoutFn?: typeof globalThis.clearTimeout
}

export interface ScrollSyncController {
  getPhase: () => ScrollSyncPhase
  beginProgrammaticScroll: (path: string) => void
  finishProgrammaticScroll: () => void
  handleUserScroll: () => void
  handleIntersections: (entries: ReadonlyArray<{ path: string; isIntersecting: boolean; top: number }>) => void
  clearVisiblePath: (path: string) => void
  dispose: () => void
}

/**
 * 4-state scroll-sync state machine (`idle` | `programmatic-scroll` | `user-scrolling` 300ms | `sync-cooldown` 200ms).
 * Suppresses IntersectionObserver echoes during programmatic jumps and cooldown so FileTree <-> DiffFeed stay loop-free.
 */
export function createScrollSyncController(options: ScrollSyncControllerOptions): ScrollSyncController {
  const setTimer = options.setTimeoutFn ?? globalThis.setTimeout.bind(globalThis)
  const clearTimer = options.clearTimeoutFn ?? globalThis.clearTimeout.bind(globalThis)

  let phase: ScrollSyncPhase = 'idle'
  let lastReportedPath: string | null = null
  let userScrollTimer: ReturnType<typeof setTimeout> | null = null
  let cooldownTimer: ReturnType<typeof setTimeout> | null = null
  let programmaticTimer: ReturnType<typeof setTimeout> | null = null
  const visibleTops = new Map<string, number>()

  const clearTimers = () => {
    if (userScrollTimer !== null) {
      clearTimer(userScrollTimer)
      userScrollTimer = null
    }

    if (cooldownTimer !== null) {
      clearTimer(cooldownTimer)
      cooldownTimer = null
    }

    if (programmaticTimer !== null) {
      clearTimer(programmaticTimer)
      programmaticTimer = null
    }
  }

  const enterCooldown = () => {
    if (programmaticTimer !== null) {
      clearTimer(programmaticTimer)
      programmaticTimer = null
    }

    if (cooldownTimer !== null) {
      clearTimer(cooldownTimer)
    }

    phase = 'sync-cooldown'
    cooldownTimer = setTimer(() => {
      cooldownTimer = null
      phase = 'idle'
    }, SYNC_COOLDOWN_MS)
  }

  const pickTopmostIntersectingPath = (): string | null => {
    if (visibleTops.size === 0) {
      return null
    }

    const ordered = options.getOrderedPaths()
    const orderIndex = new Map<string, number>()

    for (let i = 0; i < ordered.length; i += 1) {
      orderIndex.set(ordered[i]!, i)
    }

    let bestPath: string | null = null
    let bestTop = Number.POSITIVE_INFINITY
    let bestOrder = Number.POSITIVE_INFINITY

    for (const [path, top] of visibleTops) {
      const ord = orderIndex.get(path) ?? Number.POSITIVE_INFINITY

      if (bestPath === null || top < bestTop - 1 || (Math.abs(top - bestTop) <= 1 && ord < bestOrder)) {
        bestPath = path
        bestTop = top
        bestOrder = ord
      }
    }

    return bestPath
  }

  const beginProgrammaticScroll = (path: string) => {
    clearTimers()
    visibleTops.clear()
    phase = 'programmatic-scroll'

    if (lastReportedPath !== path) {
      lastReportedPath = path
      options.onActiveFileChange(path)
    }

    programmaticTimer = setTimer(() => {
      programmaticTimer = null
      enterCooldown()
    }, PROGRAMMATIC_SETTLE_MS)
  }

  const finishProgrammaticScroll = () => {
    if (phase !== 'programmatic-scroll') {
      return
    }

    enterCooldown()
  }

  const handleUserScroll = () => {
    if (phase === 'programmatic-scroll') {
      if (programmaticTimer !== null) {
        clearTimer(programmaticTimer)
      }

      programmaticTimer = setTimer(() => {
        programmaticTimer = null
        enterCooldown()
      }, PROGRAMMATIC_SETTLE_MS)
      return
    }

    if (phase === 'sync-cooldown') {
      return
    }

    phase = 'user-scrolling'

    if (userScrollTimer !== null) {
      clearTimer(userScrollTimer)
    }

    userScrollTimer = setTimer(() => {
      userScrollTimer = null

      if (phase === 'user-scrolling') {
        phase = 'idle'
      }
    }, USER_SCROLL_IDLE_MS)
  }

  const handleIntersections = (entries: ReadonlyArray<{ path: string; isIntersecting: boolean; top: number }>) => {
    for (const entry of entries) {
      if (entry.isIntersecting) {
        visibleTops.set(entry.path, entry.top)
      } else {
        visibleTops.delete(entry.path)
      }
    }

    if (phase === 'programmatic-scroll' || phase === 'sync-cooldown') {
      return
    }

    const topmost = pickTopmostIntersectingPath()

    if (topmost !== null && topmost !== lastReportedPath) {
      lastReportedPath = topmost
      options.onActiveFileChange(topmost)
    }
  }

  const clearVisiblePath = (path: string) => {
    visibleTops.delete(path)
  }

  const dispose = () => {
    clearTimers()
    visibleTops.clear()
    phase = 'idle'
  }

  return {
    getPhase: () => phase,
    beginProgrammaticScroll,
    finishProgrammaticScroll,
    handleUserScroll,
    handleIntersections,
    clearVisiblePath,
    dispose,
  }
}

export interface UseScrollSyncOptions {
  containerRef: RefObject<HTMLElement | null>
  orderedPaths: readonly string[]
  onActiveFileChange: (path: string | null) => void
  enabled?: boolean
}

export interface UseScrollSyncResult {
  registerFileElement: (path: string, element: HTMLElement | null) => void
  beginProgrammaticScroll: (path: string) => void
  getPhase: () => ScrollSyncPhase
}

/**
 * Ref-only bidirectional scroll-sync hook connecting `MultiFileDiffFeed` and `FileTree`
 * via `IntersectionObserver` (`rootMargin: '0px 0px -85% 0px'`) with zero re-renders per scroll frame.
 */
export function useScrollSync({
  containerRef,
  orderedPaths,
  onActiveFileChange,
  enabled = true,
}: UseScrollSyncOptions): UseScrollSyncResult {
  const orderedPathsRef = useRef(orderedPaths)
  const onActiveFileChangeRef = useRef(onActiveFileChange)
  const observerRef = useRef<IntersectionObserver | null>(null)
  const elementByPathRef = useRef<Map<string, HTMLElement>>(new Map())
  const pathByElementRef = useRef<WeakMap<Element, string>>(new WeakMap())
  const controllerRef = useRef<ScrollSyncController | null>(null)

  useEffect(() => {
    orderedPathsRef.current = orderedPaths
  }, [orderedPaths])

  useEffect(() => {
    onActiveFileChangeRef.current = onActiveFileChange
  }, [onActiveFileChange])

  const getOrCreateController = useCallback((): ScrollSyncController => {
    if (controllerRef.current === null) {
      controllerRef.current = createScrollSyncController({
        getOrderedPaths: () => orderedPathsRef.current,
        onActiveFileChange: (path) => {
          onActiveFileChangeRef.current(path)
        },
      })
    }

    return controllerRef.current
  }, [])

  useEffect(() => {
    const controller = getOrCreateController()

    if (!enabled) {
      return undefined
    }

    const container = containerRef.current

    if (!container) {
      return undefined
    }

    const onScroll = () => {
      controller.handleUserScroll()
    }

    const onScrollEnd = () => {
      controller.finishProgrammaticScroll()
    }

    container.addEventListener('scroll', onScroll, { passive: true })
    container.addEventListener('scrollend', onScrollEnd, { passive: true })

    let observer: IntersectionObserver | null = null

    if (typeof IntersectionObserver !== 'undefined') {
      observer = new IntersectionObserver(
        (entries) => {
          const mapped: Array<{ path: string; isIntersecting: boolean; top: number }> = []

          for (const entry of entries) {
            const path = pathByElementRef.current.get(entry.target)

            if (!path) {
              continue
            }

            mapped.push({
              path,
              isIntersecting: entry.isIntersecting,
              top: entry.boundingClientRect.top,
            })
          }

          if (mapped.length > 0) {
            controller.handleIntersections(mapped)
          }
        },
        {
          root: container,
          rootMargin: DIFF_OBSERVER_ROOT_MARGIN,
          threshold: 0,
        },
      )

      observerRef.current = observer

      for (const el of elementByPathRef.current.values()) {
        observer.observe(el)
      }
    }

    return () => {
      container.removeEventListener('scroll', onScroll)
      container.removeEventListener('scrollend', onScrollEnd)

      if (observer) {
        observer.disconnect()
      }

      if (observerRef.current === observer) {
        observerRef.current = null
      }

      controller.dispose()
    }
  }, [containerRef, enabled, getOrCreateController])

  const registerFileElement = useCallback((path: string, element: HTMLElement | null) => {
    const existing = elementByPathRef.current.get(path)

    if (existing === element) {
      return
    }

    if (existing) {
      observerRef.current?.unobserve(existing)
      elementByPathRef.current.delete(path)
      controllerRef.current?.clearVisiblePath(path)
    }

    if (element) {
      elementByPathRef.current.set(path, element)
      pathByElementRef.current.set(element, path)
      observerRef.current?.observe(element)
    }
  }, [])

  const beginProgrammaticScroll = useCallback((path: string) => {
    getOrCreateController().beginProgrammaticScroll(path)
  }, [getOrCreateController])

  const getPhase = useCallback((): ScrollSyncPhase => {
    return controllerRef.current?.getPhase() ?? 'idle'
  }, [])

  return {
    registerFileElement,
    beginProgrammaticScroll,
    getPhase,
  }
}
