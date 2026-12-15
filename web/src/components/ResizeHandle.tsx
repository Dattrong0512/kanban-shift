import { useRef, type KeyboardEvent, type PointerEvent } from 'react'

interface Props {
  value: number
  min: number
  max: number
  onChange: (value: number) => void
  label: string
}

/** Vertical splitter on the left edge of the right panel: drag, or Arrow keys (16px, Shift = 64px), Home/End. */
export function ResizeHandle({ value, min, max, onChange, label }: Props) {
  const start = useRef<{ x: number; value: number } | null>(null)
  const clamp = (v: number) => Math.min(max, Math.max(min, Math.round(v)))

  const onPointerDown = (e: PointerEvent<HTMLDivElement>) => {
    e.currentTarget.setPointerCapture(e.pointerId)
    start.current = { x: e.clientX, value }
  }
  const onPointerMove = (e: PointerEvent<HTMLDivElement>) => {
    if (!start.current) return
    // Panel sits on the right: dragging left makes it wider.
    onChange(clamp(start.current.value + (start.current.x - e.clientX)))
  }
  const onPointerUp = () => {
    start.current = null
  }
  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    const step = e.shiftKey ? 64 : 16
    if (e.key === 'ArrowLeft') onChange(clamp(value + step))
    else if (e.key === 'ArrowRight') onChange(clamp(value - step))
    else if (e.key === 'Home') onChange(max)
    else if (e.key === 'End') onChange(min)
    else return
    e.preventDefault()
  }

  return (
    <div
      role="separator"
      aria-orientation="vertical"
      aria-label={label}
      aria-valuenow={value}
      aria-valuemin={min}
      aria-valuemax={max}
      tabIndex={0}
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onKeyDown={onKeyDown}
      className="w-1 shrink-0 cursor-col-resize bg-transparent transition-colors duration-150 hover:bg-primary/40 focus-visible:bg-primary/60"
    />
  )
}
