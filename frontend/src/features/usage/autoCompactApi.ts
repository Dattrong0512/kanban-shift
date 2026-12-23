import { useSyncExternalStore } from 'react'
import { api } from '../../lib/api'

/** Sizes offered for "Auto-compact at"; the server accepts the same ones. No size means the CLI decides. */
export const AUTO_COMPACT_CHOICES = [
  100_000, 125_000, 150_000, 175_000, 200_000, 225_000, 250_000, 300_000, 400_000, 500_000, 750_000, 1_000_000,
] as const

interface AutoCompactDto {
  thresholdTokens: number | null
}

let current: number | null = null
let latestRequest = 0
const listeners = new Set<() => void>()

async function track(request: Promise<Partial<AutoCompactDto> | null>): Promise<number | null> {
  const id = ++latestRequest
  const data = await request
  const next = typeof data?.thresholdTokens === 'number' ? data.thresholdTokens : null

  // An older answer must not undo a newer choice.
  if (id === latestRequest && next !== current) {
    current = next
    listeners.forEach((listener) => listener())
  }

  return next
}

export function loadAutoCompact(signal?: AbortSignal): Promise<number | null> {
  return track(api<Partial<AutoCompactDto> | null>('/api/settings/auto-compact', { signal }))
}

export function saveAutoCompact(thresholdTokens: number | null): Promise<number | null> {
  return track(api<AutoCompactDto>('/api/settings/auto-compact', { method: 'PUT', body: { thresholdTokens } }))
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener)
  return () => {
    listeners.delete(listener)
  }
}

/** The saved size for all chats, shared by every open chat and popover. */
export function useAutoCompact(): number | null {
  return useSyncExternalStore(subscribe, () => current)
}

/** Sizes up to the model's window, plus the saved one so that the control always shows what is set. */
export function autoCompactOptions(contextWindow: number | null, saved: number | null): number[] {
  return AUTO_COMPACT_CHOICES.filter((size) => contextWindow === null || size <= contextWindow || size === saved)
}

/** What a full bar means: the chosen size, but never more than the model can hold. */
export function contextLimit(contextWindow: number | null, threshold: number | null): number | null {
  if (contextWindow === null || threshold === null) {
    return threshold ?? contextWindow
  }

  return Math.min(contextWindow, threshold)
}

/** 153.2K, 500K, 1M. */
export function formatContextTokens(tokens: number): string {
  const [value, unit] =
    tokens >= 999_950 ? [tokens / 1_000_000, 'M'] : tokens >= 1_000 ? [tokens / 1_000, 'K'] : [Math.max(0, Math.round(tokens)), '']
  return `${value.toFixed(1).replace(/\.0$/, '')}${unit}`
}
