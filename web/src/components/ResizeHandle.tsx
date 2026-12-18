import { useRef, type KeyboardEvent, type PointerEvent } from 'react'

interface Props {
  value: number
  min: number
  max: number
  onChange: (value: number) => void
  /** Optional direct-DOM drag callback so drag frames avoid React state re-renders; `onChange` commits once on pointer-up. */
  onDragChange?: (value: number) => void
  onDoubleClick?: () => void
  label: string
  orientation?: 'vertical' | 'horizontal'
}

/**
 * Accessible splitter handle:
 * - `vertical` (default): left edge of the right panel — drag left/right or ArrowLeft/ArrowRight (16px, Shift = 64px), Home/End.
 * - `horizontal`: top edge of the bottom terminal dock — drag up/down or ArrowUp/ArrowDown (16px, Shift = 64px), Home/End, double-click maximizes/restores.
 */
export function ResizeHandle({ value, min, max, onChange, onDragChange, onDoubleClick, label, orientation = 'vertical' }: Props) {
  const start = useRef<{ coord: number; value: number; lastValue: number; moved: boolean } | null>(null)
  const clamp = (v: number) => Math.min(max, Math.max(min, Math.round(v)))
  const isHorizontal = orientation === 'horizontal'

  const onPointerDown = (e: PointerEvent<HTMLDivElement>) => {
    if (typeof e.currentTarget.setPointerCapture === 'function') {
      try {
        e.currentTarget.setPointerCapture(e.pointerId)
      } catch {
        // Ignore synthetic pointer events in tests without an active pointer.
      }
    }

    start.current = { coord: isHorizontal ? e.clientY : e.clientX, value, lastValue: value, moved: false }
  }

  const onPointerMove = (e: PointerEvent<HTMLDivElement>) => {
    if (!start.current) {
      return
    }

    // Right panel grows when dragging left; bottom dock grows when dragging up.
    const coord = isHorizontal ? e.clientY : e.clientX
    const next = clamp(start.current.value + (start.current.coord - coord))
    start.current.lastValue = next
    start.current.moved = true

    if (onDragChange) {
      e.currentTarget.setAttribute('aria-valuenow', String(next))
      onDragChange(next)
      return
    }

    onChange(next)
  }

  const finishDrag = () => {
    const activeDrag = start.current
    start.current = null

    if (activeDrag && activeDrag.moved && onDragChange) {
      onChange(activeDrag.lastValue)
    }
  }

  const onPointerUp = () => {
    finishDrag()
  }

  const onPointerCancel = () => {
    finishDrag()
  }

  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    const step = e.shiftKey ? 64 : 16
    const growKey = isHorizontal ? 'ArrowUp' : 'ArrowLeft'
    const shrinkKey = isHorizontal ? 'ArrowDown' : 'ArrowRight'

    if (e.key === growKey) {
      onChange(clamp(value + step))
    } else if (e.key === shrinkKey) {
      onChange(clamp(value - step))
    } else if (e.key === 'Home') {
      onChange(max)
    } else if (e.key === 'End') {
      onChange(min)
    } else {
      return
    }

    e.preventDefault()
  }

  return (
    <div
      role="separator"
      aria-orientation={orientation}
      aria-label={label}
      aria-valuenow={value}
      aria-valuemin={min}
      aria-valuemax={max}
      tabIndex={0}
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onPointerCancel={onPointerCancel}
      onDoubleClick={onDoubleClick}
      onKeyDown={onKeyDown}
      className={
        isHorizontal
          ? 'group flex h-2 w-full shrink-0 cursor-row-resize items-center justify-center bg-transparent transition-colors duration-150 hover:bg-primary/20 focus-visible:bg-primary/40'
          : 'w-1 shrink-0 cursor-col-resize bg-transparent transition-colors duration-150 hover:bg-primary/40 focus-visible:bg-primary/60'
      }
    >
      {isHorizontal && (
        <span
          aria-hidden="true"
          className="h-1 w-10 rounded-pill bg-border transition-colors duration-150 group-hover:bg-primary/70"
        />
      )}
    </div>
  )
}
