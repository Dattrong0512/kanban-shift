import { useId } from 'react'
import type { SessionTurnPoint } from './usageApi'

export const SERIES_COLORS = [
  'var(--primary)',
  'var(--status-warning)',
  'var(--status-running)',
  'var(--status-success)',
  'var(--status-danger)',
  'var(--muted-foreground)',
] as const

export const SERIES_DOT_CLASSES = [
  'bg-primary',
  'bg-warning',
  'bg-running',
  'bg-success',
  'bg-danger',
  'bg-muted-foreground',
] as const

interface Point2D {
  x: number
  y: number
}

function buildSmoothPath(points: readonly Point2D[]): string {
  if (points.length === 0) {
    return ''
  }

  const first = points[0]

  if (!first) {
    return ''
  }

  if (points.length === 1) {
    return `M ${first.x.toFixed(1)} ${first.y.toFixed(1)}`
  }

  let d = `M ${first.x.toFixed(1)} ${first.y.toFixed(1)}`

  for (let i = 0; i < points.length - 1; i += 1) {
    const p0 = points[Math.max(0, i - 1)] ?? first
    const p1 = points[i] ?? first
    const p2 = points[i + 1] ?? first
    const p3 = points[Math.min(points.length - 1, i + 2)] ?? p2

    const cp1x = p1.x + (p2.x - p0.x) / 6
    const cp1y = p1.y + (p2.y - p0.y) / 6
    const cp2x = p2.x - (p3.x - p1.x) / 6
    const cp2y = p2.y - (p3.y - p1.y) / 6

    d += ` C ${cp1x.toFixed(1)} ${cp1y.toFixed(1)}, ${cp2x.toFixed(1)} ${cp2y.toFixed(1)}, ${p2.x.toFixed(1)} ${p2.y.toFixed(1)}`
  }

  return d
}

export interface MiniSparklineProps {
  values: readonly number[]
  label: string
  strokeVar?: string
}

/** Subtle crisp bottom sparkline for overview KPI cards (zero external dependencies, strict CSP safe). */
export function MiniSparkline({ values, label, strokeVar = 'var(--primary)' }: MiniSparklineProps) {
  const gradientId = useId()
  const width = 260
  const height = 28
  const padX = 2
  const padY = 4
  const usableW = width - padX * 2
  const usableH = height - padY * 2

  const safeValues = values.length > 0 ? values.map((v) => (Number.isFinite(v) && v > 0 ? v : 0)) : [0, 0]
  const maxVal = Math.max(...safeValues, 0)

  if (maxVal <= 0) {
    const baselineY = height - 3

    return (
      <svg
        viewBox={`0 0 ${width} ${height}`}
        preserveAspectRatio="none"
        role="img"
        aria-label={label}
        className="block h-[28px] w-full"
      >
        <line
          x1={padX}
          y1={baselineY}
          x2={width - padX}
          y2={baselineY}
          stroke={strokeVar}
          strokeWidth="1.5"
          strokeOpacity="0.45"
        />
      </svg>
    )
  }

  const count = safeValues.length
  const points: Point2D[] = safeValues.map((val, idx) => {
    const x = count === 1 ? width / 2 : padX + (idx / (count - 1)) * usableW
    const y = padY + (1 - val / maxVal) * usableH
    return { x, y }
  })

  const linePath = points
    .map((pt, idx) => `${idx === 0 ? 'M' : 'L'} ${pt.x.toFixed(1)} ${pt.y.toFixed(1)}`)
    .join(' ')
  const lastPt = points[points.length - 1]
  const firstPt = points[0]
  const areaPath =
    firstPt && lastPt
      ? `${linePath} L ${lastPt.x.toFixed(1)} ${height} L ${firstPt.x.toFixed(1)} ${height} Z`
      : ''

  return (
    <svg
      viewBox={`0 0 ${width} ${height}`}
      preserveAspectRatio="none"
      role="img"
      aria-label={label}
      className="block h-[28px] w-full"
    >
      <defs>
        <linearGradient id={gradientId} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor={strokeVar} stopOpacity="0.22" />
          <stop offset="100%" stopColor={strokeVar} stopOpacity="0" />
        </linearGradient>
      </defs>
      {areaPath && <path d={areaPath} fill={`url(#${gradientId})`} />}
      <path d={linePath} fill="none" stroke={strokeVar} strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  )
}

export interface ThroughputCacheSparklineProps {
  turns: readonly SessionTurnPoint[]
}

/** Dual-series smooth SVG sparkline (Speed tok/s + Cache hit rate %) matching the compact Session Statistics popover. */
export function ThroughputCacheSparkline({ turns }: ThroughputCacheSparklineProps) {
  const speedFillId = useId()
  const width = 264
  const height = 68
  const padX = 6
  const padTop = 8
  const padBottom = 8
  const usableW = width - padX * 2
  const usableH = height - padTop - padBottom

  const speedPoints: Point2D[] = []
  const cachePoints: Point2D[] = []

  const validSpeeds = turns
    .map((t) => t.speedTokPerSec)
    .filter((v): v is number => v !== null && Number.isFinite(v) && v >= 0)
  const maxSpeed = validSpeeds.length > 0 ? Math.max(...validSpeeds, 1) : 1
  const minSpeed = validSpeeds.length > 1 ? Math.min(...validSpeeds) * 0.85 : 0
  const speedRange = Math.max(1, maxSpeed - minSpeed)

  const count = turns.length

  for (let i = 0; i < count; i += 1) {
    const turn = turns[i]

    if (!turn) {
      continue
    }

    const x = count === 1 ? width - padX : padX + (i / (count - 1)) * usableW

    if (turn.speedTokPerSec !== null && Number.isFinite(turn.speedTokPerSec)) {
      const normalized = Math.max(0, Math.min(1, (turn.speedTokPerSec - minSpeed) / speedRange))
      const y = padTop + (1 - normalized) * usableH
      speedPoints.push({ x, y })
    }

    if (turn.cacheHitPercent !== null && Number.isFinite(turn.cacheHitPercent)) {
      const clamped = Math.max(0, Math.min(100, turn.cacheHitPercent))
      const y = padTop + (1 - clamped / 100) * usableH
      cachePoints.push({ x, y })
    }
  }

  const hasData = speedPoints.length > 0 || cachePoints.length > 0

  if (!hasData) {
    return (
      <div
        data-testid="throughput-sparkline-empty"
        className="flex h-[68px] items-center justify-center rounded-[8px] border border-dashed border-border text-[12px] text-muted-foreground"
      >
        Waiting for turn telemetry
      </div>
    )
  }

  const speedPath = buildSmoothPath(speedPoints)
  const cachePath = buildSmoothPath(cachePoints)
  const firstSpeed = speedPoints[0]
  const lastSpeed = speedPoints[speedPoints.length - 1]
  const lastCache = cachePoints[cachePoints.length - 1]
  const speedArea =
    speedPoints.length > 1 && firstSpeed && lastSpeed
      ? `${speedPath} L ${lastSpeed.x.toFixed(1)} ${height - padBottom} L ${firstSpeed.x.toFixed(1)} ${height - padBottom} Z`
      : ''

  const baselineY = padTop + usableH * 0.62

  return (
    <svg
      viewBox={`0 0 ${width} ${height}`}
      role="img"
      aria-label="Throughput speed and cache hit rate over recent turns"
      data-testid="throughput-cache-sparkline"
      className="block h-[68px] w-full overflow-visible"
    >
      <defs>
        <linearGradient id={speedFillId} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor="var(--primary)" stopOpacity="0.20" />
          <stop offset="100%" stopColor="var(--primary)" stopOpacity="0" />
        </linearGradient>
      </defs>

      <line
        x1={padX}
        y1={baselineY}
        x2={width - padX}
        y2={baselineY}
        stroke="var(--border)"
        strokeWidth="1"
        strokeDasharray="3 3"
      />

      {speedArea && <path d={speedArea} fill={`url(#${speedFillId})`} />}

      {cachePoints.length > 1 && (
        <path
          d={cachePath}
          fill="none"
          stroke="var(--status-success)"
          strokeWidth="1.6"
          strokeLinecap="round"
          strokeLinejoin="round"
        />
      )}

      {speedPoints.length > 1 && (
        <path
          d={speedPath}
          fill="none"
          stroke="var(--primary)"
          strokeWidth="1.8"
          strokeLinecap="round"
          strokeLinejoin="round"
        />
      )}

      {lastCache && (
        <circle
          cx={lastCache.x}
          cy={lastCache.y}
          r="3"
          fill="var(--status-success)"
          stroke="var(--surface)"
          strokeWidth="1.5"
        />
      )}

      {lastSpeed && (
        <circle
          cx={lastSpeed.x}
          cy={lastSpeed.y}
          r="3.2"
          fill="var(--primary)"
          stroke="var(--surface)"
          strokeWidth="1.5"
        />
      )}
    </svg>
  )
}

export interface DonutSlice {
  id: string
  label: string
  value: number
  formattedValue: string
  sharePercent: number
}

export interface DistributionDonutProps {
  slices: readonly DonutSlice[]
  centerPrimary: string
  centerSecondary: string
  ariaLabel: string
  emptyText?: string
}

/** Crisp zero-dependency SVG donut chart with centered metric and model legend. */
export function DistributionDonut({
  slices,
  centerPrimary,
  centerSecondary,
  ariaLabel,
  emptyText = 'No data available',
}: DistributionDonutProps) {
  const size = 148
  const strokeWidth = 14
  const radius = (size - strokeWidth) / 2
  const circumference = 2 * Math.PI * radius
  const positiveSlices = slices.filter((s) => Number.isFinite(s.value) && s.value > 0)
  const total = positiveSlices.reduce((sum, s) => sum + s.value, 0)

  const segments: Array<{
    slice: DonutSlice
    color: string
    dashLength: number
    dashOffset: number
  }> = []

  if (total > 0) {
    let accumulated = 0

    for (let idx = 0; idx < positiveSlices.length; idx += 1) {
      const slice = positiveSlices[idx]

      if (!slice) {
        continue
      }

      const fraction = slice.value / total
      const rawLength = fraction * circumference
      const gap = positiveSlices.length > 1 ? Math.min(2.5, rawLength * 0.25) : 0
      const dashLength = Math.max(1, rawLength - gap)
      const dashOffset = -accumulated
      accumulated += rawLength

      segments.push({
        slice,
        color: SERIES_COLORS[idx % SERIES_COLORS.length] ?? 'var(--primary)',
        dashLength,
        dashOffset,
      })
    }
  }

  return (
    <div className="flex flex-col items-center gap-5 sm:flex-row sm:items-center">
      <div className="relative size-[148px] shrink-0">
        <svg viewBox={`0 0 ${size} ${size}`} role="img" aria-label={ariaLabel} className="size-full -rotate-90">
          <circle
            cx={size / 2}
            cy={size / 2}
            r={radius}
            fill="none"
            stroke="var(--muted)"
            strokeWidth={strokeWidth}
          />
          {segments.map((seg) => (
            <circle
              key={seg.slice.id}
              cx={size / 2}
              cy={size / 2}
              r={radius}
              fill="none"
              stroke={seg.color}
              strokeWidth={strokeWidth}
              strokeDasharray={`${seg.dashLength.toFixed(2)} ${circumference.toFixed(2)}`}
              strokeDashoffset={seg.dashOffset.toFixed(2)}
              strokeLinecap="butt"
            >
              <title>{`${seg.slice.label}: ${seg.slice.formattedValue} (${seg.slice.sharePercent.toFixed(1)}%)`}</title>
            </circle>
          ))}
        </svg>
        <div className="pointer-events-none absolute inset-0 flex flex-col items-center justify-center text-center">
          <span className="max-w-[96px] truncate font-mono text-[16px] font-semibold tabular-nums text-foreground">
            {centerPrimary}
          </span>
          <span className="text-[12px] text-muted-foreground">{centerSecondary}</span>
        </div>
      </div>

      {positiveSlices.length === 0 ? (
        <div className="flex-1 text-[13px] text-muted-foreground">{emptyText}</div>
      ) : (
        <ul className="m-0 flex w-full flex-1 list-none flex-col gap-2.5 p-0">
          {positiveSlices.slice(0, 6).map((slice, idx) => {
            const dotClass = SERIES_DOT_CLASSES[idx % SERIES_DOT_CLASSES.length] ?? 'bg-primary'

            return (
              <li key={slice.id} className="flex items-center justify-between gap-3 text-[13px]">
                <span className="flex min-w-0 items-center gap-2">
                  <span aria-hidden="true" className={`inline-block size-2.5 shrink-0 rounded-full ${dotClass}`} />
                  <span className="truncate font-mono text-[12.5px] text-foreground" title={slice.label}>
                    {slice.label}
                  </span>
                </span>
                <span className="flex shrink-0 items-center gap-3 font-mono text-[12.5px] tabular-nums">
                  <span className="font-medium text-foreground">{slice.formattedValue}</span>
                  <span className="w-[46px] text-right text-muted-foreground">{slice.sharePercent.toFixed(1)}%</span>
                </span>
              </li>
            )
          })}
        </ul>
      )}
    </div>
  )
}

export interface ProgressTrackProps {
  percent: number
  pacePercent?: number | null
  tone?: 'primary' | 'warning' | 'danger' | 'muted'
  ariaLabel: string
  heightClass?: string
}

const PROGRESS_TONE_CLASS: Record<NonNullable<ProgressTrackProps['tone']>, string> = {
  primary: 'bg-primary',
  warning: 'bg-warning',
  danger: 'bg-danger',
  muted: 'bg-muted-foreground/50',
}

/** CSP-safe full-width progress bar with optional elapsed pace tick marker. */
export function ProgressTrack({
  percent,
  pacePercent = null,
  tone = 'primary',
  ariaLabel,
  heightClass = 'h-2',
}: ProgressTrackProps) {
  const clamped = Math.max(0, Math.min(100, Number.isFinite(percent) ? percent : 0))
  const clampedPace =
    pacePercent !== null && Number.isFinite(pacePercent) ? Math.max(1, Math.min(99, pacePercent)) : null

  return (
    <div
      role="progressbar"
      aria-label={ariaLabel}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={Math.round(clamped)}
      className={`relative w-full rounded-full bg-muted ${heightClass}`}
    >
      <div className="h-full w-full overflow-hidden rounded-full">
        <span
          aria-hidden="true"
          ref={(el) => {
            if (el) {
              el.style.width = `${clamped.toFixed(1)}%`
            }
          }}
          className={`block h-full rounded-full transition-[width] duration-200 ease-out ${PROGRESS_TONE_CLASS[tone]}`}
        />
      </div>
      {clampedPace !== null && (
        <span
          aria-hidden="true"
          title={`Expected pace: ${Math.round(clampedPace)}%`}
          ref={(el) => {
            if (el) {
              el.style.left = `${clampedPace.toFixed(1)}%`
            }
          }}
          className="pointer-events-none absolute top-[-3px] h-[14px] w-[2px] -translate-x-1/2 rounded-full bg-foreground/75"
        />
      )}
    </div>
  )
}

export interface ContextRingIconProps {
  percent: number | null
}

/** Compact 14px circular ring indicator for SessionStatsTrigger pill. */
export function ContextRingIcon({ percent }: ContextRingIconProps) {
  const size = 14
  const strokeWidth = 2.2
  const radius = (size - strokeWidth) / 2
  const circumference = 2 * Math.PI * radius
  const clamped = percent !== null && Number.isFinite(percent) ? Math.max(0, Math.min(100, percent)) : 0
  const dash = (clamped / 100) * circumference
  const strokeColor =
    clamped >= 90 ? 'var(--status-danger)' : clamped >= 70 ? 'var(--status-warning)' : 'var(--primary)'

  return (
    <svg aria-hidden="true" viewBox={`0 0 ${size} ${size}`} className="size-3.5 shrink-0 -rotate-90">
      <circle cx={size / 2} cy={size / 2} r={radius} fill="none" stroke="var(--border)" strokeWidth={strokeWidth} />
      {clamped > 0 && (
        <circle
          cx={size / 2}
          cy={size / 2}
          r={radius}
          fill="none"
          stroke={strokeColor}
          strokeWidth={strokeWidth}
          strokeDasharray={`${dash.toFixed(2)} ${circumference.toFixed(2)}`}
          strokeLinecap="round"
        />
      )}
    </svg>
  )
}
