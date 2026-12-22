import { useRef, type KeyboardEvent, type PointerEvent } from 'react'

interface Props {
  value: number
  min: number
  max: number
  onChange: (value: number) => void
  /** Optional live-drag callback for direct DOM updates during pointer movement; final value commits via `onChange` on pointer-up. */
  onDrag?: (value: number) => void
  /** Alias for `onDrag` supported for direct-DOM drag frames. */
  onDragChange?: (value: number) => void
  /** Optional lifecycle hooks invoked when a pointer drag begins moving and when it finishes. */
  onDragStart?: () => void
  onDragEnd?: () => void
  onDoubleClick?: () => void
  label: string
  orientation?: 'vertical' | 'horizontal'
}

/**
 * Accessible splitter handle:
 * - `vertical` (default): left edge of the right panel — drag left/right or ArrowLeft/ArrowRight (16px, Shift = 64px), Home/End.
 * - `horizontal`: top edge of the bottom terminal dock — drag up/down or ArrowUp/ArrowDown (16px, Shift = 64px), Home/End, double-click maximizes/restores.
 */
export function ResizeHandle({
  value,
  min,
  max,
  onChange,
  onDrag,
  onDragChange,
  onDragStart,
  onDragEnd,
  onDoubleClick,
  label,
  orientation = 'vertical',
}: Props) {
  const start = useRef<{ coord: number; value: number; latest: number; moved: boolean } | null>(null)
  const clamp = (v: number) => Math.min(max, Math.max(min, Math.round(v)))
  const isHorizontal = orientation === 'horizontal'
  const dragCallback = onDrag ?? onDragChange

  const onPointerDown = (e: PointerEvent<HTMLDivElement>) => {
    if (typeof e.currentTarget.setPointerCapture === 'function') {
      try {
        e.currentTarget.setPointerCapture(e.pointerId)
      } catch {
        // Synthetic pointer events in tests may not have an active pointer id to capture.
      }
    }

    start.current = { coord: isHorizontal ? e.clientY : e.clientX, value, latest: value, moved: false }
  }

  const onPointerMove = (e: PointerEvent<HTMLDivElement>) => {
    if (!start.current) {
      return
    }

    // Right panel grows when dragging left; bottom dock grows when dragging up.
    const coord = isHorizontal ? e.clientY : e.clientX
    const next = clamp(start.current.value + (start.current.coord - coord))
    const firstMove = !start.current.moved
    start.current.latest = next
    start.current.moved = true

    if (firstMove) {
      onDragStart?.()
    }

    if (dragCallback) {
      e.currentTarget.setAttribute('aria-valuenow', String(next))
      dragCallback(next)
      return
    }

    onChange(next)
  }

  const finishDrag = () => {
    const active = start.current
    start.current = null

    if (active && active.moved) {
      if (dragCallback) {
        onChange(active.latest)
      }

      onDragEnd?.()
    }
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
      onPointerUp={finishDrag}
      onPointerCancel={finishDrag}
      onDoubleClick={onDoubleClick}
      onKeyDown={onKeyDown}
      className={
        isHorizontal
          ? 'group flex h-2 w-full shrink-0 cursor-row-resize items-center justify-center bg-transparent transition-colors duration-150 hover:bg-primary/20 focus-visible:bg-primary/40'
          : 'group flex w-2 shrink-0 cursor-col-resize items-center justify-center border-x border-border bg-surface transition-colors duration-150 hover:bg-primary/20 focus-visible:bg-primary/40'
      }
    >
      <span
        aria-hidden="true"
        className={`rounded-pill bg-subtle-foreground/50 transition-colors duration-150 group-hover:bg-primary ${isHorizontal ? 'h-1 w-10' : 'h-8 w-0.5'}`}
      />
    </div>
  )
}
