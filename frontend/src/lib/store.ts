import { useCallback, useRef, useSyncExternalStore } from 'react'

export type EqualityFn<T> = (a: T, b: T) => boolean

export interface ReadonlyStore<out T = unknown> {
  getState: () => T
  subscribe: (listener: () => void) => () => void
}

export interface Store<T> extends ReadonlyStore<T> {
  setState: (updater: T | ((prev: T) => T)) => void
  getListenerCount: () => number
}

export interface ProjectStoreEntry<T> {
  store: Store<T>
  syncCount: number
  requestId: number
}

export interface ProjectStoreRegistry<T> {
  emptyStore: Store<T>
  getStore: (key: string | null) => Store<T>
  getEntry: (key: string) => ProjectStoreEntry<T>
  getState: (key: string | null) => T
  acquire: (key: string) => { isFirst: boolean; release: () => void }
  resetAll: () => void
}

function isPlainObject(value: unknown): value is Record<string, unknown> {
  if (typeof value !== 'object' || value === null) {
    return false
  }

  const proto = Object.getPrototypeOf(value)
  return proto === Object.prototype || proto === null
}

/** Shallow equality for primitives, arrays, Maps, Sets, and plain objects. */
export function shallowEqual<T>(a: T, b: T): boolean {
  if (Object.is(a, b)) {
    return true
  }

  if (typeof a !== 'object' || a === null || typeof b !== 'object' || b === null) {
    return false
  }

  if (Array.isArray(a) || Array.isArray(b)) {
    if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) {
      return false
    }

    for (let i = 0; i < a.length; i++) {
      if (!Object.is(a[i], b[i])) {
        return false
      }
    }

    return true
  }

  if (a instanceof Map || b instanceof Map) {
    if (!(a instanceof Map) || !(b instanceof Map) || a.size !== b.size) {
      return false
    }

    for (const [key, value] of a) {
      if (!b.has(key) || !Object.is(value, b.get(key))) {
        return false
      }
    }

    return true
  }

  if (a instanceof Set || b instanceof Set) {
    if (!(a instanceof Set) || !(b instanceof Set) || a.size !== b.size) {
      return false
    }

    for (const value of a) {
      if (!b.has(value)) {
        return false
      }
    }

    return true
  }

  if (!isPlainObject(a) || !isPlainObject(b)) {
    return false
  }

  const keysA = Object.keys(a)
  const keysB = Object.keys(b)

  if (keysA.length !== keysB.length) {
    return false
  }

  for (const key of keysA) {
    if (!Object.prototype.hasOwnProperty.call(b, key) || !Object.is(a[key], b[key])) {
      return false
    }
  }

  return true
}

/** Recursive structural equality for JSON-like DTO snapshots (primitives, arrays, Maps, Sets, plain objects). */
export function structuralEqual<T>(a: T, b: T): boolean {
  if (Object.is(a, b)) {
    return true
  }

  if (typeof a !== 'object' || a === null || typeof b !== 'object' || b === null) {
    return false
  }

  if (Array.isArray(a) || Array.isArray(b)) {
    if (!Array.isArray(a) || !Array.isArray(b) || a.length !== b.length) {
      return false
    }

    for (let i = 0; i < a.length; i++) {
      if (!structuralEqual(a[i], b[i])) {
        return false
      }
    }

    return true
  }

  if (a instanceof Map || b instanceof Map) {
    if (!(a instanceof Map) || !(b instanceof Map) || a.size !== b.size) {
      return false
    }

    for (const [key, value] of a) {
      if (!b.has(key) || !structuralEqual(value, b.get(key))) {
        return false
      }
    }

    return true
  }

  if (a instanceof Set || b instanceof Set) {
    if (!(a instanceof Set) || !(b instanceof Set) || a.size !== b.size) {
      return false
    }

    for (const value of a) {
      if (!b.has(value)) {
        return false
      }
    }

    return true
  }

  if (!isPlainObject(a) || !isPlainObject(b)) {
    return false
  }

  const keysA = Object.keys(a)
  const keysB = Object.keys(b)

  if (keysA.length !== keysB.length) {
    return false
  }

  for (const key of keysA) {
    if (!Object.prototype.hasOwnProperty.call(b, key) || !structuralEqual(a[key], b[key])) {
      return false
    }
  }

  return true
}

/** Returns `prev` when structurally equal to `next`, preserving object identity for memoized children. */
export function preserveItem<T>(prev: T | null | undefined, next: T, isEqual: EqualityFn<T> = structuralEqual): T {
  if (prev !== null && prev !== undefined && isEqual(prev, next)) {
    return prev
  }

  return next
}

/**
 * Structural sharing for keyed arrays: reuses existing item references when unchanged,
 * and returns the original `prev` array reference when order and every item reference match.
 */
export function preserveArrayItems<T>(
  prev: readonly T[],
  next: readonly T[],
  getKey: (item: T) => string,
  isEqual: EqualityFn<T> = structuralEqual,
): T[] {
  if (prev.length === 0 && next.length === 0) {
    return prev as T[]
  }

  const prevByKey = new Map<string, T>()

  for (const item of prev) {
    prevByKey.set(getKey(item), item)
  }

  let sameAsPrev = prev.length === next.length
  const result = new Array<T>(next.length)

  for (let i = 0; i < next.length; i++) {
    const incoming = next[i]!
    const existing = prevByKey.get(getKey(incoming))
    const chosen = existing !== undefined && isEqual(existing, incoming) ? existing : incoming
    result[i] = chosen

    if (sameAsPrev && !Object.is(chosen, prev[i])) {
      sameAsPrev = false
    }
  }

  return sameAsPrev ? (prev as T[]) : result
}

/**
 * Structural sharing for Maps: reuses existing value references for equal entries,
 * and returns the original `prev` Map reference when size and every entry reference match.
 */
export function preserveMapValues<K, V>(
  prev: ReadonlyMap<K, V>,
  next: ReadonlyMap<K, V>,
  isEqual: EqualityFn<V> = structuralEqual,
): Map<K, V> {
  if (prev.size === 0 && next.size === 0) {
    return prev as Map<K, V>
  }

  let sameAsPrev = prev.size === next.size
  const result = new Map<K, V>()

  for (const [key, incoming] of next) {
    const hasExisting = prev.has(key)
    const existing = hasExisting ? prev.get(key) : undefined
    const chosen = hasExisting && existing !== undefined && isEqual(existing, incoming) ? existing : incoming
    result.set(key, chosen)

    if (sameAsPrev && (!hasExisting || !Object.is(chosen, existing))) {
      sameAsPrev = false
    }
  }

  return sameAsPrev ? (prev as Map<K, V>) : result
}

/** Creates a minimal external store compatible with React's `useSyncExternalStore`. */
export function createStore<T>(initial: T, onEmptyListeners?: () => void): Store<T> {
  let state = initial
  const listeners = new Set<() => void>()

  const getState = () => state

  const setState = (updater: T | ((prev: T) => T)) => {
    const next = typeof updater === 'function' ? (updater as (prev: T) => T)(state) : updater

    if (Object.is(next, state)) {
      return
    }

    state = next

    for (const listener of listeners) {
      listener()
    }
  }

  const subscribe = (listener: () => void) => {
    listeners.add(listener)
    return () => {
      listeners.delete(listener)

      if (listeners.size === 0) {
        onEmptyListeners?.()
      }
    }
  }

  const getListenerCount = () => listeners.size

  return {
    getState,
    setState,
    subscribe,
    getListenerCount,
  }
}

/** Creates a keyed registry of project-scoped stores with automatic ref-counted cleanup on unmount. */
export function createProjectStoreRegistry<T>(createInitial: () => T): ProjectStoreRegistry<T> {
  const emptyStore = createStore<T>(createInitial())
  const entries = new Map<string, ProjectStoreEntry<T>>()

  const maybeDelete = (key: string) => {
    const entry = entries.get(key)

    if (entry && entry.syncCount === 0 && entry.store.getListenerCount() === 0) {
      entries.delete(key)
    }
  }

  const getEntry = (key: string): ProjectStoreEntry<T> => {
    let entry = entries.get(key)

    if (!entry) {
      entry = {
        store: createStore<T>(createInitial(), () => {
          maybeDelete(key)
        }),
        syncCount: 0,
        requestId: 0,
      }
      entries.set(key, entry)
    }

    return entry
  }

  const getStore = (key: string | null): Store<T> => {
    if (!key) {
      return emptyStore
    }

    return getEntry(key).store
  }

  const getState = (key: string | null): T => {
    if (!key) {
      return emptyStore.getState()
    }

    const entry = entries.get(key)
    return entry ? entry.store.getState() : emptyStore.getState()
  }

  const acquire = (key: string) => {
    const entry = getEntry(key)
    const isFirst = entry.syncCount === 0
    entry.syncCount += 1
    let released = false

    const release = () => {
      if (released) {
        return
      }

      released = true
      entry.syncCount = Math.max(0, entry.syncCount - 1)

      if (entry.syncCount === 0) {
        entry.requestId += 1
        entry.store.setState(createInitial())
        maybeDelete(key)
      }
    }

    return { isFirst, release }
  }

  const resetAll = () => {
    for (const entry of entries.values()) {
      entry.syncCount = 0
      entry.requestId += 1
      entry.store.setState(createInitial())
    }

    entries.clear()
  }

  return {
    emptyStore,
    getStore,
    getEntry,
    getState,
    acquire,
    resetAll,
  }
}

interface SelectorCache<T, S> {
  hasValue: boolean
  state: T | undefined
  selector: ((state: T) => S) | undefined
  value: S | undefined
}

/** Subscribes to a selected slice of an external store; skips re-renders when `isEqual(prev, next)` holds. */
export function useStore<T, S>(
  store: Store<T>,
  selector: (state: T) => S,
  isEqual: EqualityFn<S> = Object.is,
): S {
  const cacheRef = useRef<SelectorCache<T, S>>({
    hasValue: false,
    state: undefined,
    selector: undefined,
    value: undefined,
  })

  const getSnapshot = useCallback(() => {
    const nextState = store.getState()
    const cache = cacheRef.current

    if (cache.hasValue && Object.is(cache.state, nextState) && Object.is(cache.selector, selector)) {
      return cache.value as S
    }

    const nextValue = selector(nextState)

    if (cache.hasValue && isEqual(cache.value as S, nextValue)) {
      cache.state = nextState
      cache.selector = selector
      return cache.value as S
    }

    cache.hasValue = true
    cache.state = nextState
    cache.selector = selector
    cache.value = nextValue
    return nextValue
  }, [store, selector, isEqual])

  return useSyncExternalStore(store.subscribe, getSnapshot, getSnapshot)
}

interface MultiStoreCache<S> {
  hasValue: boolean
  states: unknown[]
  selector: (() => S) | undefined
  value: S | undefined
}

/** Subscribes to multiple external stores with a single derived selector and equality guard. */
export function useMultiStore<S>(
  stores: readonly ReadonlyStore[],
  selector: () => S,
  isEqual: EqualityFn<S> = Object.is,
): S {
  const cacheRef = useRef<MultiStoreCache<S>>({
    hasValue: false,
    states: [],
    selector: undefined,
    value: undefined,
  })

  const subscribe = useCallback(
    (listener: () => void) => {
      const unsubscribes = stores.map((s) => s.subscribe(listener))
      return () => {
        for (const unsub of unsubscribes) {
          unsub()
        }
      }
    },
    [stores],
  )

  const getSnapshot = useCallback(() => {
    const cache = cacheRef.current
    const nextStates = stores.map((s) => s.getState())

    if (
      cache.hasValue &&
      Object.is(cache.selector, selector) &&
      cache.states.length === nextStates.length &&
      cache.states.every((st, idx) => Object.is(st, nextStates[idx]))
    ) {
      return cache.value as S
    }

    const nextValue = selector()

    if (cache.hasValue && isEqual(cache.value as S, nextValue)) {
      cache.states = nextStates
      cache.selector = selector
      return cache.value as S
    }

    cache.hasValue = true
    cache.states = nextStates
    cache.selector = selector
    cache.value = nextValue
    return nextValue
  }, [stores, selector, isEqual])

  return useSyncExternalStore(subscribe, getSnapshot, getSnapshot)
}
