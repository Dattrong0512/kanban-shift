import { useState } from 'react'
import { formatBucketRange, formatShortDateTime, type ModelHealthBucket } from './usageApi'
import { ChartTip } from './UsageCharts'

function healthBucketTone(bucket: ModelHealthBucket): { className: string; status: string } {
  const total = bucket.okCount + bucket.errorCount + bucket.rateLimitCount

  if (total <= 0) {
    return { className: 'text-muted-foreground', status: 'Idle' }
  }

  if (bucket.errorCount === 0 && bucket.rateLimitCount === 0) {
    return { className: 'text-success', status: 'Healthy' }
  }

  if (bucket.okCount === 0 && bucket.rateLimitCount === 0 && bucket.errorCount > 0) {
    return { className: 'text-danger', status: 'Error' }
  }

  return { className: 'text-warning', status: 'Mixed / rate-limited' }
}

const MAX_HEALTH_BUCKETS = 40

function downsample(buckets: readonly ModelHealthBucket[]): ModelHealthBucket[] {
  if (buckets.length <= MAX_HEALTH_BUCKETS) {
    return [...buckets]
  }

  const result: ModelHealthBucket[] = []
  const step = buckets.length / MAX_HEALTH_BUCKETS

  for (let i = 0; i < MAX_HEALTH_BUCKETS; i += 1) {
    const start = Math.floor(i * step)
    const end = Math.max(start + 1, Math.floor((i + 1) * step))
    const first = buckets[start]

    if (!first) {
      continue
    }

    let okCount = 0
    let errorCount = 0
    let rateLimitCount = 0

    for (let j = start; j < end && j < buckets.length; j += 1) {
      const item = buckets[j]

      if (!item) {
        continue
      }

      okCount += item.okCount
      errorCount += item.errorCount
      rateLimitCount += item.rateLimitCount
    }

    result.push({
      bucketStartMs: first.bucketStartMs,
      okCount,
      errorCount,
      rateLimitCount,
    })
  }

  return result
}

/** Requests per interval for one model. Each bar is its own target and shows its counts. */
export function HealthBars({ model, buckets: source }: { model: string; buckets: readonly ModelHealthBucket[] }) {
  const buckets = downsample(source)
  const [active, setActive] = useState<number | null>(null)
  const peak = Math.max(1, ...buckets.map((bucket) => bucket.okCount + bucket.errorCount + bucket.rateLimitCount))
  const shown = active === null ? null : (buckets[active] ?? null)
  const step = (buckets[1]?.bucketStartMs ?? 0) - (buckets[0]?.bucketStartMs ?? 0)

  return (
    <div className="relative w-full min-w-32">
      <div role="list" aria-label={`${model} health buckets`} className="flex items-center overflow-hidden">
        {buckets.map((bucket, idx) => {
          const requests = bucket.okCount + bucket.errorCount + bucket.rateLimitCount
          const height = requests ? Math.max(4, Math.round(40 * requests / peak)) : 1
          const { className, status } = healthBucketTone(bucket)

          return (
            <span
              key={`${bucket.bucketStartMs}:${idx}`}
              role="listitem"
              aria-label={`${model} ${formatShortDateTime(bucket.bucketStartMs)}: ${status} (${bucket.okCount} ok, ${bucket.errorCount} error, ${bucket.rateLimitCount} rate-limited)`}
              onPointerEnter={() => setActive(idx)}
              onPointerLeave={() => setActive(null)}
              className={`min-w-0 flex-1 rounded-[2px] px-[1.5px] ${active === idx ? 'bg-muted' : ''}`}
            >
              <svg aria-hidden="true" viewBox="0 0 10 40" preserveAspectRatio="none" className="h-6 w-full">
                <rect x="0" y={40 - height} width="10" height={height} rx="1" fill="currentColor" className={className} />
              </svg>
            </span>
          )
        })}
      </div>
      {shown && active !== null && (
        <ChartTip xPercent={((active + 0.5) / buckets.length) * 100}>
          <span className="font-semibold text-foreground">
            {healthBucketTone(shown).status}: {(shown.okCount + shown.errorCount + shown.rateLimitCount).toLocaleString()} requests
          </span>
          <span className="tabular-nums">{shown.okCount} ok · {shown.errorCount} error · {shown.rateLimitCount} rate-limited</span>
          <span className="tabular-nums">
            {step > 0 ? formatBucketRange(shown.bucketStartMs, shown.bucketStartMs + step) : formatShortDateTime(shown.bucketStartMs)}
          </span>
        </ChartTip>
      )}
    </div>
  )
}
