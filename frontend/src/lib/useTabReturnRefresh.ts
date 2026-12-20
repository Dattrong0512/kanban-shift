import { useEffect, useRef } from 'react'

/**
 * Invokes `onReturn` whenever the user returns to this browser tab via window `focus`
 * or `document` `visibilitychange` (`visibilityState === 'visible'`), throttled so rapid
 * paired events only trigger one refresh.
 */
export function useTabReturnRefresh(onReturn: () => void, enabled = true, minIntervalMs = 1500): void {
  const callbackRef = useRef(onReturn)
  const lastFiredRef = useRef(0)

  useEffect(() => {
    callbackRef.current = onReturn
  }, [onReturn])

  useEffect(() => {
    if (!enabled) {
      return undefined
    }

    const trigger = () => {
      const now = Date.now()

      if (now - lastFiredRef.current < minIntervalMs) {
        return
      }

      lastFiredRef.current = now
      callbackRef.current()
    }

    const onVisibility = () => {
      if (document.visibilityState === 'visible') {
        trigger()
      }
    }

    window.addEventListener('focus', trigger)
    document.addEventListener('visibilitychange', onVisibility)

    return () => {
      window.removeEventListener('focus', trigger)
      document.removeEventListener('visibilitychange', onVisibility)
    }
  }, [enabled, minIntervalMs])
}
