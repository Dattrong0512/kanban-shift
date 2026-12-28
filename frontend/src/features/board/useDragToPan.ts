import { useCallback, type PointerEvent as ReactPointerEvent } from 'react'

const INTERACTIVE = '[data-card], button, a, input, select, textarea, [role="menu"], [role="dialog"]'
const PANNING = ['cursor-grabbing', 'select-none']

/** True when the pointer is on the element's own scrollbar, which must keep working. */
function onScrollbar(target: Element, x: number, y: number): boolean {
  const box = target.getBoundingClientRect()
  return (
    (target.scrollWidth > target.clientWidth && y >= box.top + target.clientTop + target.clientHeight) ||
    (target.scrollHeight > target.clientHeight && x >= box.left + target.clientLeft + target.clientWidth)
  )
}

/**
 * Hold the mouse on empty space and drag to scroll sideways. Cards and controls keep their own behaviour; touch scrolls by itself.
 * With `areaSelector`, the element is only a frame: its own empty space scrolls the area inside it, and its content keeps its own behaviour.
 */
export function useDragToPan(areaSelector?: string) {
  return useCallback((e: ReactPointerEvent<HTMLElement>) => {
    const host = e.currentTarget
    const target = e.target as Element
    const area = areaSelector ? host.querySelector<HTMLElement>(areaSelector) : host

    if (!area || (area !== host && target !== host)) {
      return
    }

    if (e.pointerType !== 'mouse' || e.button !== 0 || target.closest(INTERACTIVE) || onScrollbar(target, e.clientX, e.clientY)) {
      return
    }

    const startX = e.clientX
    const startScroll = area.scrollLeft
    host.classList.add(...PANNING)

    const move = (event: PointerEvent) => {
      area.scrollLeft = startScroll - (event.clientX - startX)
    }

    const stop = () => {
      host.classList.remove(...PANNING)
      window.removeEventListener('pointermove', move)
      window.removeEventListener('pointerup', stop)
      window.removeEventListener('pointercancel', stop)
      window.removeEventListener('blur', stop)
    }

    window.addEventListener('pointermove', move)
    window.addEventListener('pointerup', stop)
    window.addEventListener('pointercancel', stop)
    window.addEventListener('blur', stop)
  }, [areaSelector])
}
