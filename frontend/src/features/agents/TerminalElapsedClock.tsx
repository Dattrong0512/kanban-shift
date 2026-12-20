import { memo, useEffect, useState } from 'react'
import { Clock } from 'lucide-react'

export interface TerminalElapsedClockProps {
  startedAt: number | null
  createdAt: number
  endedAt: number | null
  isRunning: boolean
  active: boolean
}

export function formatTerminalDuration(elapsedMs: number): string {
  const totalSeconds = Math.max(0, Math.floor(elapsedMs / 1000))
  const hours = Math.floor(totalSeconds / 3600)
  const minutes = Math.floor((totalSeconds % 3600) / 60)
  const seconds = totalSeconds % 60
  const mm = String(minutes).padStart(2, '0')
  const ss = String(seconds).padStart(2, '0')

  if (hours > 0) {
    return `${hours}:${mm}:${ss}`
  }

  return `${mm}:${ss}`
}

/**
 * Isolated 1-second session duration clock.
 * Ticks ONLY while its terminal is running and its tab is active/visible, preventing TerminalView re-renders.
 */
export const TerminalElapsedClock = memo(function TerminalElapsedClock({
  startedAt,
  createdAt,
  endedAt,
  isRunning,
  active,
}: TerminalElapsedClockProps) {
  const [nowMs, setNowMs] = useState<number>(() => Date.now())

  useEffect(() => {
    if (!isRunning || !active) {
      return undefined
    }

    const tick = () => {
      if (typeof document !== 'undefined' && document.hidden) {
        return
      }

      setNowMs(Date.now())
    }

    const timer = window.setInterval(tick, 1000)

    const onVisibilityChange = () => {
      if (!document.hidden) {
        setNowMs(Date.now())
      }
    }

    if (typeof document !== 'undefined') {
      document.addEventListener('visibilitychange', onVisibilityChange)
    }

    return () => {
      window.clearInterval(timer)

      if (typeof document !== 'undefined') {
        document.removeEventListener('visibilitychange', onVisibilityChange)
      }
    }
  }, [isRunning, active])

  const startReference = startedAt ?? createdAt
  const endReference = isRunning ? nowMs : (endedAt ?? nowMs)
  const elapsedText = formatTerminalDuration(Math.max(0, endReference - startReference))

  return (
    <span
      aria-label={`Elapsed ${elapsedText}`}
      title="Session duration"
      className="inline-flex items-center gap-1 px-1.5 font-mono text-[12px] text-muted-foreground"
    >
      <Clock aria-hidden="true" className="size-3 shrink-0" />
      <span>{elapsedText}</span>
    </span>
  )
})
