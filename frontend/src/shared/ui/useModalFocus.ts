import { useEffect, useRef, type RefObject } from 'react'

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

interface Options {
  open: boolean
  busy?: boolean
  onCancel: () => void
}

/** Modal keyboard behaviour: focus the chosen control, keep Tab inside, Escape cancels, and restore the opener's focus. */
export function useModalFocus<TDialog extends HTMLElement, TInitial extends HTMLElement>({
  open,
  busy = false,
  onCancel,
}: Options): { dialogRef: RefObject<TDialog | null>; initialFocusRef: RefObject<TInitial | null> } {
  const dialogRef = useRef<TDialog>(null)
  const initialFocusRef = useRef<TInitial>(null)
  const onCancelRef = useRef(onCancel)
  const busyRef = useRef(busy)

  useEffect(() => {
    onCancelRef.current = onCancel
    busyRef.current = busy
  }, [onCancel, busy])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    initialFocusRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.defaultPrevented || dialogRef.current?.querySelector('[aria-modal="true"]')) {
        return
      }

      if (e.key === 'Escape') {
        if (!busyRef.current) {
          e.preventDefault()
          onCancelRef.current()
        }

        return
      }

      if (e.key !== 'Tab') {
        return
      }

      const container = dialogRef.current

      if (!container) {
        return
      }

      const focusable = Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR))

      if (focusable.length === 0) {
        e.preventDefault()
        container.focus()
        return
      }

      const first = focusable[0]!
      const last = focusable[focusable.length - 1]!
      const active = document.activeElement instanceof HTMLElement ? document.activeElement : null
      const inside = active !== null && container.contains(active)

      if (e.shiftKey) {
        if (!inside || active === first) {
          e.preventDefault()
          last.focus()
        }
      } else if (!inside || active === last) {
        e.preventDefault()
        first.focus()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previousFocus && previousFocus.isConnected) {
        previousFocus.focus()
      }
    }
  }, [open])

  return { dialogRef, initialFocusRef }
}
