import { DICTATION_MAX_SECONDS, DICTATION_SAMPLE_RATE } from './dictationContract'

export const WAVEFORM_BAR_COUNT = 16
export const MAX_PCM_SAMPLES = DICTATION_SAMPLE_RATE * DICTATION_MAX_SECONDS

export function downmixToMono(channels: readonly Float32Array[]): Float32Array {
  if (channels.length === 0) {
    return new Float32Array(0)
  }

  const first = channels[0]

  if (!first || first.length === 0) {
    return new Float32Array(0)
  }

  if (channels.length === 1) {
    return new Float32Array(first)
  }

  const length = first.length
  const mono = new Float32Array(length)
  const count = channels.length

  for (let i = 0; i < length; i++) {
    let sum = 0

    for (let c = 0; c < count; c++) {
      sum += channels[c]?.[i] ?? 0
    }

    mono[i] = sum / count
  }

  return mono
}

export function computeRmsLevel(samples: Float32Array): number {
  if (samples.length === 0) {
    return 0
  }

  let sumSq = 0

  for (let i = 0; i < samples.length; i++) {
    const sample = samples[i] ?? 0
    sumSq += sample * sample
  }

  const rms = Math.sqrt(sumSq / samples.length)
  return Math.max(0, Math.min(1, rms * 2.5))
}

export function levelToStep(level: number): number {
  if (!Number.isFinite(level) || level <= 0.01) {
    return 0
  }

  return Math.max(1, Math.min(10, Math.round(level * 10)))
}

function concatChunks(chunks: readonly Float32Array[]): Float32Array {
  let total = 0

  for (const chunk of chunks) {
    total += chunk.length
  }

  if (total === 0) {
    return new Float32Array(0)
  }

  const merged = new Float32Array(total)
  let offset = 0

  for (const chunk of chunks) {
    merged.set(chunk, offset)
    offset += chunk.length
  }

  return merged
}

/**
 * Resamples mono Float32 chunks from sourceSampleRate to 16 kHz and encodes
 * signed 16-bit little-endian mono PCM capped at DICTATION_MAX_SECONDS.
 */
export function encodePcm16Mono16k(
  chunks: readonly Float32Array[],
  sourceSampleRate: number,
  maxSamples = MAX_PCM_SAMPLES,
): ArrayBuffer {
  if (!Number.isFinite(sourceSampleRate) || sourceSampleRate <= 0) {
    return new ArrayBuffer(0)
  }

  const source = concatChunks(chunks)

  if (source.length === 0 || maxSamples <= 0) {
    return new ArrayBuffer(0)
  }

  const ratio = sourceSampleRate / DICTATION_SAMPLE_RATE
  const targetLength = Math.min(maxSamples, Math.floor(source.length / ratio))

  if (targetLength <= 0) {
    return new ArrayBuffer(0)
  }

  const buffer = new ArrayBuffer(targetLength * 2)
  const view = new DataView(buffer)

  for (let i = 0; i < targetLength; i++) {
    let sample: number

    if (sourceSampleRate === DICTATION_SAMPLE_RATE) {
      sample = source[i] ?? 0
    } else {
      const pos = i * ratio
      const idx = Math.floor(pos)
      const frac = pos - idx
      const a = source[idx] ?? 0
      const b = source[Math.min(source.length - 1, idx + 1)] ?? a
      sample = a + (b - a) * frac
    }

    const clamped = Math.max(-1, Math.min(1, sample))
    const int16 = clamped < 0 ? Math.trunc(clamped * 0x8000) : Math.trunc(clamped * 0x7fff)
    view.setInt16(i * 2, int16, true)
  }

  return buffer
}
