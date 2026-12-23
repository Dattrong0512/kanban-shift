import { lazy, useState, type ComponentType } from 'react'

type PropsOf<T> = T extends ComponentType<infer P> ? P : never

export type Preloadable<P> = ComponentType<P> & { preload: () => Promise<void> }

/**
 * A lazy component whose code can be fetched ahead of time. Once it is there, the component renders at once:
 * React holds back what follows a loading state for about 300 ms, for every nested one.
 */
export function preloadable<T extends ComponentType<never>>(
  load: () => Promise<{ default: T }>,
): Preloadable<PropsOf<T>> {
  // The caller sees the real props; inside, they are only passed on.
  const loadAny = load as unknown as () => Promise<{ default: ComponentType<object> }>
  const Lazy = lazy(loadAny)
  let loaded: ComponentType<object> | null = null

  function Screen(props: object) {
    // Fixed for the life of this instance, so a preload that finishes later does not remount it.
    const [Component] = useState<ComponentType<object>>(() => loaded ?? Lazy)
    return <Component {...props} />
  }

  const preload = async () => {
    if (loaded) {
      return
    }

    try {
      loaded = (await loadAny()).default
    } catch {
      // The screen itself loads again and reports the problem when it is opened.
    }
  }

  return Object.assign(Screen, { preload }) as unknown as Preloadable<PropsOf<T>>
}
