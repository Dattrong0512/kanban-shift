import { DICTATION_MAX_SECONDS } from './dictationContract'
import { computeRmsLevel, downmixToMono, encodePcm16Mono16k } from './pcm'

export interface MicrophoneCaptureHandle {
  stop(): Promise<ArrayBuffer>
  dispose(): void
}

export interface MicrophoneCaptureOptions {
  onLevel: (level: number) => void
  onElapsed: (seconds: number) => void
  onEnded: () => void
  onPermissionLost: () => void
  onMaxDuration: () => void
}

export function supportsAudioCapture(): boolean {
  return (
    typeof navigator !== 'undefined' &&
    typeof navigator.mediaDevices?.getUserMedia === 'function' &&
    typeof globalThis.AudioContext === 'function'
  )
}

/**
 * Captures audio-only input from the local microphone and converts it to
 * 16-bit mono 16 kHz PCM on stop. Zero audio data is ever logged.
 */
export async function startMicrophoneCapture(
  options: MicrophoneCaptureOptions,
): Promise<MicrophoneCaptureHandle> {
  const stream = await navigator.mediaDevices.getUserMedia({ audio: true })
  const audioContext = new AudioContext()
  const sourceSampleRate = audioContext.sampleRate
  const chunks: Float32Array[] = []
  let capturedSourceSamples = 0
  const maxSourceSamples = Math.floor(sourceSampleRate * DICTATION_MAX_SECONDS)
  let released = false
  let maxTriggered = false
  let lastReportedSecond = -1

  const source = audioContext.createMediaStreamSource(stream)
  const processor = audioContext.createScriptProcessor(4096, 1, 1)

  let permissionStatus: PermissionStatus | null = null
  const handlePermissionChange = () => {
    if (released) {
      return
    }

    if (permissionStatus?.state === 'denied') {
      dispose()
      options.onPermissionLost()
    }
  }

  const handleTrackEnded = () => {
    if (released) {
      return
    }

    dispose()
    options.onEnded()
  }

  const releaseTracks = () => {
    for (const track of stream.getTracks()) {
      track.removeEventListener('ended', handleTrackEnded)
      try {
        track.stop()
      } catch {
        // Ignore errors from already-ended tracks.
      }
    }
  }

  const dispose = () => {
    if (released) {
      return
    }

    released = true
    processor.onaudioprocess = null

    try {
      source.disconnect()
    } catch {
      // Ignore disconnect errors during teardown.
    }

    try {
      processor.disconnect()
    } catch {
      // Ignore disconnect errors during teardown.
    }

    if (permissionStatus) {
      permissionStatus.removeEventListener('change', handlePermissionChange)
      permissionStatus = null
    }

    releaseTracks()
    chunks.length = 0
    void audioContext.close().catch(() => undefined)
  }

  const stop = async (): Promise<ArrayBuffer> => {
    if (released) {
      return new ArrayBuffer(0)
    }

    const recorded = chunks.slice()
    dispose()
    return encodePcm16Mono16k(recorded, sourceSampleRate)
  }

  for (const track of stream.getAudioTracks()) {
    track.addEventListener('ended', handleTrackEnded)
  }

  if (typeof navigator.permissions?.query === 'function') {
    navigator.permissions
      .query({ name: 'microphone' as PermissionName })
      .then((status) => {
        if (released) {
          return
        }

        permissionStatus = status
        permissionStatus.addEventListener('change', handlePermissionChange)

        if (status.state === 'denied') {
          dispose()
          options.onPermissionLost()
        }
      })
      .catch(() => undefined)
  }

  processor.onaudioprocess = (event) => {
    if (released) {
      return
    }

    const input = event.inputBuffer
    const channels: Float32Array[] = []

    for (let c = 0; c < input.numberOfChannels; c++) {
      channels.push(input.getChannelData(c))
    }

    const mono = downmixToMono(channels)

    if (mono.length === 0) {
      return
    }

    const remaining = maxSourceSamples - capturedSourceSamples

    if (remaining <= 0) {
      if (!maxTriggered) {
        maxTriggered = true
        options.onMaxDuration()
      }
      return
    }

    const accepted = mono.length > remaining ? mono.subarray(0, remaining) : mono
    chunks.push(new Float32Array(accepted))
    capturedSourceSamples += accepted.length

    options.onLevel(computeRmsLevel(accepted))

    const elapsedSeconds = Math.min(DICTATION_MAX_SECONDS, Math.floor(capturedSourceSamples / sourceSampleRate))

    if (elapsedSeconds !== lastReportedSecond) {
      lastReportedSecond = elapsedSeconds
      options.onElapsed(elapsedSeconds)
    }

    if (capturedSourceSamples >= maxSourceSamples && !maxTriggered) {
      maxTriggered = true
      options.onMaxDuration()
    }
  }

  source.connect(processor)
  processor.connect(audioContext.destination)

  return { stop, dispose }
}
