import type { Language } from '../../lib/desktop'

export interface DictationStatus {
  engine: 'ready' | 'missing'
  model: 'ready' | 'missing'
}

export interface DictationProgress {
  task: 'import' | 'download' | 'transcribe'
  percent: number
}

export type DictationSetup =
  | { state: 'ready' | 'canceled' }
  | { state: 'failed'; reason: 'busy' | 'checksum' | 'format' | 'language' | 'space' | 'file' | 'network' }

export const DICTATION_SAMPLE_RATE = 16_000
export const DICTATION_MAX_SECONDS = 120
// Matches desktop/src/modelDownload.ts MODEL_SOURCE (whisper.cpp multilingual ggml-base.bin).
export const DICTATION_MODEL_BYTES = 147_951_465
export const DICTATION_MODEL_SIZE_MB = Math.round(DICTATION_MODEL_BYTES / 1_000_000)

export type DictationResult =
  | { state: 'done'; text: string }
  | { state: 'empty' | 'canceled' }
  | { state: 'failed'; reason: 'busy' | 'audio' | 'setup' | 'engine' }

export type MicrophoneAccess = 'ready' | 'denied' | 'click'

export interface DesktopDictation {
  getStatus(): Promise<DictationStatus & { help: string | null }>
  importModel(sha256: string): Promise<DictationSetup>
  downloadModel?(): Promise<DictationSetup>
  openMicrophone(): Promise<MicrophoneAccess>
  transcribe(audio: ArrayBuffer, language: Language): Promise<DictationResult>
  cancel(): Promise<void>
  onProgress(listener: (progress: DictationProgress) => void): () => void
}

export function supportsModelDownload(
  bridge: DesktopDictation,
): bridge is DesktopDictation & { downloadModel: () => Promise<DictationSetup> } {
  return typeof bridge.downloadModel === 'function'
}

const SHA256_RE = /^[0-9a-f]{64}$/

export function normalizeSha256(value: string): string {
  return value.trim().toLowerCase()
}

export function isValidSha256(value: string): boolean {
  return SHA256_RE.test(normalizeSha256(value))
}

function isDesktopDictation(value: unknown): value is DesktopDictation {
  if (!value || typeof value !== 'object') {
    return false
  }

  const candidate = value as Record<string, unknown>
  return (
    typeof candidate.getStatus === 'function' &&
    typeof candidate.importModel === 'function' &&
    typeof candidate.openMicrophone === 'function' &&
    typeof candidate.transcribe === 'function' &&
    typeof candidate.cancel === 'function' &&
    typeof candidate.onProgress === 'function'
  )
}

/** Narrow runtime guard for the desktop dictation bridge without modifying src/lib/desktop.ts. */
export function getDesktopDictation(win?: Window | null): DesktopDictation | null {
  const target = win === undefined ? (typeof window !== 'undefined' ? window : null) : win

  if (!target || typeof target !== 'object') {
    return null
  }

  const desktopBridge = (target as unknown as { kanbanshiftDesktop?: unknown }).kanbanshiftDesktop

  if (!desktopBridge || typeof desktopBridge !== 'object') {
    return null
  }

  const dictation = (desktopBridge as Record<string, unknown>).dictation
  return isDesktopDictation(dictation) ? dictation : null
}
