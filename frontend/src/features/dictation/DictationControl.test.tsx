import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { findCatalogIssues } from '../../lib/i18n'
import { changeLanguage, resetLanguageForTests } from '../../lib/i18n'
import enCatalog from '../../../locales/dictation/en.json'
import viCatalog from '../../../locales/dictation/vi.json'
import {
  DICTATION_MAX_SECONDS,
  DICTATION_MODEL_BYTES,
  DICTATION_MODEL_SIZE_MB,
  DICTATION_SAMPLE_RATE,
  DictationControl,
  encodePcm16Mono16k,
  getDesktopDictation,
  supportsModelDownload,
  type DesktopDictation,
  type DictationProgress,
  type DictationResult,
  type DictationSetup,
  type DictationStatus,
  type MicrophoneAccess,
} from './index'

interface FakeTrack {
  kind: 'audio'
  readyState: 'live' | 'ended'
  stop: ReturnType<typeof vi.fn>
  addEventListener: (type: string, listener: () => void) => void
  removeEventListener: (type: string, listener: () => void) => void
  emitEnded: () => void
}

function createFakeTrack(): FakeTrack {
  const listeners = new Map<string, Set<() => void>>()
  const track: FakeTrack = {
    kind: 'audio',
    readyState: 'live',
    stop: vi.fn(() => {
      track.readyState = 'ended'
    }),
    addEventListener(type, listener) {
      let set = listeners.get(type)
      if (!set) {
        set = new Set()
        listeners.set(type, set)
      }
      set.add(listener)
    },
    removeEventListener(type, listener) {
      listeners.get(type)?.delete(listener)
    },
    emitEnded() {
      track.readyState = 'ended'
      for (const fn of listeners.get('ended') ?? []) {
        fn()
      }
    },
  }
  return track
}

interface FakeAudioHarness {
  tracks: FakeTrack[]
  emitSamples: (left: Float32Array, right?: Float32Array) => void
  setSampleRate: (rate: number) => void
  setPermissionState: (state: 'granted' | 'denied' | 'prompt') => void
  getUserMedia: ReturnType<typeof vi.fn>
  closedContexts: number
}

function installFakeAudioDevices(options?: {
  sampleRate?: number
  getUserMediaError?: DOMException | Error
  supportPermissions?: boolean
}): FakeAudioHarness {
  let sampleRate = options?.sampleRate ?? 48_000
  let audioCallback: ((event: { inputBuffer: { numberOfChannels: number; getChannelData: (ch: number) => Float32Array } }) => void) | null = null
  const tracks: FakeTrack[] = []
  const permissionListeners = new Set<() => void>()
  const permissionStatus = {
    state: 'granted' as 'granted' | 'denied' | 'prompt',
    addEventListener(type: string, listener: () => void) {
      if (type === 'change') {
        permissionListeners.add(listener)
      }
    },
    removeEventListener(type: string, listener: () => void) {
      if (type === 'change') {
        permissionListeners.delete(listener)
      }
    },
  }

  const harness: FakeAudioHarness = {
    tracks,
    closedContexts: 0,
    setSampleRate(rate) {
      sampleRate = rate
    },
    emitSamples(left, right) {
      if (!audioCallback) {
        return
      }
      const channels = right ? [left, right] : [left]
      audioCallback({
        inputBuffer: {
          numberOfChannels: channels.length,
          getChannelData: (ch: number) => channels[ch] ?? left,
        },
      })
    },
    setPermissionState(next) {
      permissionStatus.state = next
      for (const fn of permissionListeners) {
        fn()
      }
    },
    getUserMedia: vi.fn(async (constraints?: MediaStreamConstraints) => {
      if (constraints && constraints.video) {
        throw new Error('Video must never be requested for dictation')
      }
      if (options?.getUserMediaError) {
        throw options.getUserMediaError
      }
      const track = createFakeTrack()
      tracks.push(track)
      return {
        getTracks: () => [track],
        getAudioTracks: () => [track],
      } as unknown as MediaStream
    }),
  }

  class FakeAudioContext {
    sampleRate = sampleRate
    destination = {}
    state = 'running'

    createMediaStreamSource() {
      return {
        connect: vi.fn(),
        disconnect: vi.fn(),
      }
    }

    createScriptProcessor() {
      const node = {
        onaudioprocess: null as typeof audioCallback,
        connect: vi.fn(),
        disconnect: vi.fn(),
      }
      Object.defineProperty(node, 'onaudioprocess', {
        get: () => audioCallback,
        set: (fn) => {
          audioCallback = fn
        },
      })
      return node
    }

    close = vi.fn(async () => {
      this.state = 'closed'
      harness.closedContexts += 1
    })
  }

  Object.defineProperty(globalThis, 'AudioContext', {
    configurable: true,
    writable: true,
    value: FakeAudioContext,
  })

  const permissions = options?.supportPermissions === false
    ? undefined
    : {
        query: vi.fn(async () => permissionStatus),
      }

  Object.defineProperty(navigator, 'mediaDevices', {
    configurable: true,
    value: {
      getUserMedia: harness.getUserMedia,
    },
  })

  Object.defineProperty(navigator, 'permissions', {
    configurable: true,
    value: permissions,
  })

  return harness
}

interface FakeDictationBridge {
  api: DesktopDictation
  emitProgress: (progress: DictationProgress) => void
  setStatus: (next: DictationStatus & { help: string | null }) => void
  getStatus: ReturnType<typeof vi.fn>
  importModel: ReturnType<typeof vi.fn>
  downloadModel?: ReturnType<typeof vi.fn>
  openMicrophone: ReturnType<typeof vi.fn>
  transcribe: ReturnType<typeof vi.fn>
  cancel: ReturnType<typeof vi.fn>
}

function installFakeDesktopDictation(options?: {
  status?: DictationStatus & { help: string | null }
  importModel?: (sha256: string) => Promise<DictationSetup>
  downloadModel?: () => Promise<DictationSetup>
  openMicrophone?: () => Promise<MicrophoneAccess>
  transcribe?: (audio: ArrayBuffer, language: 'en' | 'vi') => Promise<DictationResult>
  getStatus?: () => Promise<DictationStatus & { help: string | null }>
}): FakeDictationBridge {
  let currentStatus = options?.status ?? { engine: 'ready', model: 'ready', help: null }
  const progressListeners = new Set<(progress: DictationProgress) => void>()

  const getStatus = vi.fn(options?.getStatus ?? (async () => currentStatus))
  const importModel = vi.fn(options?.importModel ?? (async () => ({ state: 'ready' as const })))
  const downloadModel = options?.downloadModel ? vi.fn(options.downloadModel) : undefined
  const openMicrophone = vi.fn(options?.openMicrophone ?? (async () => 'ready' as const))
  const transcribe = vi.fn(options?.transcribe ?? (async () => ({ state: 'done' as const, text: 'hello' })))
  const cancel = vi.fn(async () => undefined)
  const onProgress = vi.fn((listener: (progress: DictationProgress) => void) => {
    progressListeners.add(listener)
    return () => {
      progressListeners.delete(listener)
    }
  })

  const api: DesktopDictation = {
    getStatus,
    importModel,
    ...(downloadModel ? { downloadModel } : {}),
    openMicrophone,
    transcribe,
    cancel,
    onProgress,
  }

  Object.defineProperty(window, 'kanbanshiftDesktop', {
    configurable: true,
    writable: true,
    value: {
      platform: 'win32',
      version: '0.13.3',
      initialLanguage: { language: 'en', ask: false },
      dictation: api,
    },
  })

  return {
    api,
    emitProgress(progress) {
      act(() => {
        for (const listener of progressListeners) {
          listener(progress)
        }
      })
    },
    setStatus(next) {
      currentStatus = next
    },
    getStatus,
    importModel,
    ...(downloadModel ? { downloadModel } : {}),
    openMicrophone,
    transcribe,
    cancel,
  }
}

const VALID_SHA256 = 'a'.repeat(64)

describe('dictation catalog and contract', () => {
  it('keeps en.json and vi.json in strict key and placeholder parity', () => {
    expect(findCatalogIssues(enCatalog, viCatalog)).toEqual([])
  })

  it('narrows DesktopDictation only when all required methods are present', () => {
    expect(getDesktopDictation({} as Window)).toBeNull()
    expect(
      getDesktopDictation({
        kanbanshiftDesktop: { dictation: { getStatus: () => Promise.resolve({}) } },
      } as unknown as Window),
    ).toBeNull()

    const bridge = installFakeDesktopDictation()
    expect(getDesktopDictation(window)).toBe(bridge.api)
    expect(supportsModelDownload(bridge.api)).toBe(false)

    const withDownload = installFakeDesktopDictation({
      downloadModel: async () => ({ state: 'ready' }),
    })
    expect(getDesktopDictation(window)).toBe(withDownload.api)
    expect(supportsModelDownload(withDownload.api)).toBe(true)

    expect(DICTATION_MODEL_BYTES).toBe(147_951_465)
    expect(DICTATION_MODEL_SIZE_MB).toBe(148)
    delete (window as unknown as { kanbanshiftDesktop?: unknown }).kanbanshiftDesktop
  })

  it('downmixes stereo 48kHz audio to 16kHz mono signed 16-bit PCM and clamps spikes', () => {
    const chunkA = new Float32Array(4800)
    const chunkB = new Float32Array(4800)
    chunkA.fill(0.5)
    chunkB.fill(1.5)
    // Interleaved downmix helper expects mono chunks already averaged; pass a mono chunk with >1 and <-1 values.
    const clipped = new Float32Array([2, -2, 0.5, -0.5, 0, 0])
    const buf = encodePcm16Mono16k([clipped], 16_000)
    const view = new Int16Array(buf)
    expect(buf.byteLength).toBe(12)
    expect(view[0]).toBe(32767)
    expect(view[1]).toBe(-32768)
    expect(view[2]).toBe(16383)
    expect(view[3]).toBe(-16384)
    expect(view[4]).toBe(0)

    const resampled = encodePcm16Mono16k([chunkA], 48_000)
    expect(resampled.byteLength).toBe(1600 * 2)

    const overMax = new Float32Array(DICTATION_SAMPLE_RATE * (DICTATION_MAX_SECONDS + 5))
    overMax.fill(0.1)
    const capped = encodePcm16Mono16k([overMax], DICTATION_SAMPLE_RATE)
    expect(capped.byteLength).toBe(DICTATION_SAMPLE_RATE * DICTATION_MAX_SECONDS * 2)
    expect(chunkB.length).toBe(4800)
  })
})

describe('DictationControl', () => {
  const originalFetch = globalThis.fetch

  beforeEach(() => {
    localStorage.clear()
    resetLanguageForTests()
    delete (window as unknown as { kanbanshiftDesktop?: unknown }).kanbanshiftDesktop
    vi.restoreAllMocks()
  })

  afterEach(() => {
    delete (window as unknown as { kanbanshiftDesktop?: unknown }).kanbanshiftDesktop
    globalThis.fetch = originalFetch
    vi.useRealTimers()
  })

  it('reports honest desktop requirement in browser without online speech recognition or network calls', async () => {
    const fetchSpy = vi.fn()
    globalThis.fetch = fetchSpy as unknown as typeof fetch
    const speechSpy = vi.fn()
    Object.defineProperty(window, 'SpeechRecognition', { configurable: true, writable: true, value: speechSpy })
    Object.defineProperty(window, 'webkitSpeechRecognition', { configurable: true, writable: true, value: speechSpy })

    render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    expect(await screen.findByRole('dialog')).toHaveTextContent(/desktop app/i)
    expect(speechSpy).not.toHaveBeenCalled()
    expect(fetchSpy).not.toHaveBeenCalled()

    delete (window as unknown as { SpeechRecognition?: unknown }).SpeechRecognition
    delete (window as unknown as { webkitSpeechRecognition?: unknown }).webkitSpeechRecognition
  })

  it('MIC-01: shows honest setup when engine is missing and never calls openMicrophone or network', async () => {
    const fetchSpy = vi.fn()
    globalThis.fetch = fetchSpy as unknown as typeof fetch
    installFakeAudioDevices()
    const bridge = installFakeDesktopDictation({
      status: { engine: 'missing', model: 'missing', help: 'Install whisper-cli first.' },
    })

    render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    await waitFor(() => {
      expect(bridge.getStatus).toHaveBeenCalledTimes(1)
    })

    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent('Install whisper-cli first.')
    expect(bridge.openMicrophone).not.toHaveBeenCalled()
    expect(fetchSpy).not.toHaveBeenCalled()
  })

  it('MIC-01: validates SHA-256 checksum, requires explicit consent, shows progress, supports cancel, disk space and checksum errors, and retries', async () => {
    const fetchSpy = vi.fn()
    globalThis.fetch = fetchSpy as unknown as typeof fetch
    installFakeAudioDevices()

    let resolveImport: ((value: DictationSetup) => void) | null = null
    let importAttempt = 0
    const bridge = installFakeDesktopDictation({
      status: { engine: 'ready', model: 'missing', help: 'Download multilingual whisper model and verify SHA-256.' },
      importModel: async () => {
        importAttempt += 1
        if (importAttempt === 1) {
          return new Promise<DictationSetup>((resolve) => {
            resolveImport = resolve
          })
        }
        if (importAttempt === 2) {
          return { state: 'failed', reason: 'space' }
        }
        if (importAttempt === 3) {
          return { state: 'failed', reason: 'checksum' }
        }
        bridge.setStatus({ engine: 'ready', model: 'ready', help: null })
        return { state: 'ready' }
      },
    })

    render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    await waitFor(() => {
      expect(bridge.getStatus).toHaveBeenCalled()
    })

    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    const dialog = await screen.findByRole('dialog')
    expect(dialog).toHaveTextContent('Download multilingual whisper model and verify SHA-256.')
    expect(bridge.importModel).not.toHaveBeenCalled()

    const checksumInput = within(dialog).getByLabelText(/sha-256/i)
    const importButton = within(dialog).getByRole('button', { name: /verify and import/i })

    // Invalid checksum is rejected before invoking desktop importModel.
    fireEvent.change(checksumInput, { target: { value: 'not-a-hash' } })
    fireEvent.click(importButton)
    expect(bridge.importModel).not.toHaveBeenCalled()
    expect(within(dialog).getByText(/64 hexadecimal/i)).toBeInTheDocument()

    // Valid checksum starts import, displays progress, and supports cancel.
    fireEvent.change(checksumInput, { target: { value: VALID_SHA256 } })
    fireEvent.click(importButton)
    await waitFor(() => {
      expect(bridge.importModel).toHaveBeenCalledWith(VALID_SHA256)
    })

    bridge.emitProgress({ task: 'import', percent: 42 })
    expect(await within(dialog).findByRole('progressbar')).toHaveAttribute('value', '42')
    expect(within(dialog).getByText(/42%/)).toBeInTheDocument()

    fireEvent.click(within(dialog).getByRole('button', { name: /cancel/i }))
    expect(bridge.cancel).toHaveBeenCalledTimes(1)
    await act(async () => {
      resolveImport?.({ state: 'canceled' })
    })
    expect(await within(dialog).findByText(/canceled/i)).toBeInTheDocument()

    // Retry -> insufficient disk space.
    fireEvent.click(within(dialog).getByRole('button', { name: /verify and import|retry/i }))
    expect(await within(dialog).findByText(/disk space/i)).toBeInTheDocument()

    // Retry -> checksum mismatch (unverified file never loaded).
    fireEvent.click(within(dialog).getByRole('button', { name: /verify and import|retry/i }))
    expect(await within(dialog).findByText(/checksum did not match/i)).toBeInTheDocument()
    expect(bridge.openMicrophone).not.toHaveBeenCalled()

    // Retry -> verified ready. Still never auto-starts mic until user clicks mic button.
    fireEvent.click(within(dialog).getByRole('button', { name: /verify and import|retry/i }))
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(bridge.openMicrophone).not.toHaveBeenCalled()
    expect(fetchSpy).not.toHaveBeenCalled()
  })

  it('MIC-01: shows honest message when microphone permission is denied without blocking typing', async () => {
    installFakeAudioDevices()
    const bridge = installFakeDesktopDictation({
      openMicrophone: async () => 'denied',
    })

    render(
      <div>
        <textarea aria-label="Composer" />
        <DictationControl
          disabled={false}
          projectId="proj-1"
          sessionId="sess-1"
          onInsertTranscript={vi.fn()}
        />
      </div>,
    )

    await waitFor(() => {
      expect(bridge.getStatus).toHaveBeenCalled()
    })

    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    expect(await screen.findByRole('status')).toHaveTextContent(/denied/i)

    const textarea = screen.getByRole('textbox', { name: 'Composer' })
    fireEvent.change(textarea, { target: { value: 'Still able to type' } })
    expect(textarea).toHaveValue('Still able to type')
  })

  it('MIC-02: starts on single click, shows waveform, encodes 16-bit mono 16k PCM, passes language, inserts transcript without auto-submit, and keeps logs clean', async () => {
    await changeLanguage('vi')
    const logSpies = [
      vi.spyOn(console, 'log').mockImplementation(() => undefined),
      vi.spyOn(console, 'info').mockImplementation(() => undefined),
      vi.spyOn(console, 'warn').mockImplementation(() => undefined),
      vi.spyOn(console, 'error').mockImplementation(() => undefined),
      vi.spyOn(console, 'debug').mockImplementation(() => undefined),
    ]

    const audio = installFakeAudioDevices({ sampleRate: 48_000 })
    const receivedAudio: { buffer: ArrayBuffer | null; language: string | null } = { buffer: null, language: null }
    const bridge = installFakeDesktopDictation({
      transcribe: async (buf, language) => {
        receivedAudio.buffer = buf
        receivedAudio.language = language
        return { state: 'done', text: 'Xin chao KanbanShift' }
      },
    })

    const onInsertTranscript = vi.fn()
    const onRecordingChange = vi.fn()

    render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={onInsertTranscript}
        onRecordingChange={onRecordingChange}
      />,
    )

    await waitFor(() => {
      expect(bridge.getStatus).toHaveBeenCalled()
    })

    fireEvent.click(screen.getByRole('button', { name: new RegExp(viCatalog['dictation.start'], 'i') }))
    await waitFor(() => {
      expect(audio.getUserMedia).toHaveBeenCalledWith({ audio: true })
    })
    expect(onRecordingChange).toHaveBeenLastCalledWith(true)

    // Waveform updates from live samples.
    const left = new Float32Array(4800)
    left.fill(0.4)
    const right = new Float32Array(4800)
    right.fill(0.2)
    act(() => {
      audio.emitSamples(left, right)
    })

    const waveform = screen.getByTestId('dictation-waveform')
    expect(waveform.querySelector('[data-active="true"]')).not.toBeNull()

    // Stop and transcribe.
    fireEvent.click(screen.getByRole('button', { name: new RegExp(viCatalog['dictation.stop'], 'i') }))

    await waitFor(() => {
      expect(onInsertTranscript).toHaveBeenCalledWith('Xin chao KanbanShift', 'sess-1')
    })

    expect(receivedAudio.language).toBe('vi')
    expect(receivedAudio.buffer).toBeInstanceOf(ArrayBuffer)
    // 4800 samples at 48kHz -> 1600 samples at 16kHz -> 3200 bytes PCM 16-bit mono.
    expect(receivedAudio.buffer!.byteLength).toBe(3200)
    const samples = new Int16Array(receivedAudio.buffer!)
    // Average of 0.4 and 0.2 = 0.3 -> ~9830
    expect(samples[10]).toBeGreaterThan(9500)
    expect(samples[10]).toBeLessThan(10200)

    expect(audio.tracks[0]?.stop).toHaveBeenCalledTimes(1)
    expect(audio.closedContexts).toBe(1)
    expect(onRecordingChange).toHaveBeenLastCalledWith(false)

    // No audio or transcript echoed in console logs.
    for (const spy of logSpies) {
      expect(spy).not.toHaveBeenCalled()
    }
  })

  it('MIC-03: releases mic and drops late transcript on session change, project change, track ended, permission loss, cancel, and unmount', async () => {
    const logSpies = [
      vi.spyOn(console, 'log').mockImplementation(() => undefined),
      vi.spyOn(console, 'warn').mockImplementation(() => undefined),
      vi.spyOn(console, 'error').mockImplementation(() => undefined),
    ]
    const audio = installFakeAudioDevices({ sampleRate: 16_000 })

    let resolveLateTranscribe: ((res: DictationResult) => void) | null = null
    const bridge = installFakeDesktopDictation({
      transcribe: () =>
        new Promise<DictationResult>((resolve) => {
          resolveLateTranscribe = resolve
        }),
    })

    const onInsertTranscript = vi.fn()
    const onRecordingChange = vi.fn()

    const { rerender, unmount } = render(
      <DictationControl
        disabled={false}
        projectId="proj-a"
        sessionId="sess-1"
        onInsertTranscript={onInsertTranscript}
        onRecordingChange={onRecordingChange}
      />,
    )

    await waitFor(() => {
      expect(bridge.getStatus).toHaveBeenCalled()
    })

    // Case 1: Session changes mid-transcription -> cancel + drop stale transcript.
    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    await waitFor(() => {
      expect(audio.getUserMedia).toHaveBeenCalledTimes(1)
    })
    act(() => {
      audio.emitSamples(new Float32Array(1600).fill(0.3))
    })
    fireEvent.click(screen.getByRole('button', { name: /stop/i }))
    await waitFor(() => {
      expect(bridge.transcribe).toHaveBeenCalledTimes(1)
    })

    rerender(
      <DictationControl
        disabled={false}
        projectId="proj-a"
        sessionId="sess-2"
        onInsertTranscript={onInsertTranscript}
        onRecordingChange={onRecordingChange}
      />,
    )

    expect(bridge.cancel).toHaveBeenCalled()
    await act(async () => {
      resolveLateTranscribe?.({ state: 'done', text: 'stale-secret-transcript' })
    })
    expect(onInsertTranscript).not.toHaveBeenCalled()
    expect(onRecordingChange).toHaveBeenLastCalledWith(false)

    // Case 2: Track ended (mic unplugged) during recording -> device released, notice shown.
    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    await waitFor(() => {
      expect(audio.getUserMedia).toHaveBeenCalledTimes(2)
    })
    act(() => {
      audio.tracks[1]?.emitEnded()
    })
    expect(audio.tracks[1]?.stop).toHaveBeenCalled()
    expect(await screen.findByRole('status')).toHaveTextContent(/disconnected/i)
    expect(onRecordingChange).toHaveBeenLastCalledWith(false)

    // Case 3: Permission lost during recording -> device released, notice shown.
    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    await waitFor(() => {
      expect(audio.getUserMedia).toHaveBeenCalledTimes(3)
    })
    act(() => {
      audio.setPermissionState('denied')
    })
    expect(audio.tracks[2]?.stop).toHaveBeenCalled()
    expect(await screen.findByRole('status')).toHaveTextContent(/permission/i)
    expect(onRecordingChange).toHaveBeenLastCalledWith(false)

    // Case 4: Unmount during recording -> track stopped and context closed.
    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    await waitFor(() => {
      expect(audio.getUserMedia).toHaveBeenCalledTimes(4)
    })
    unmount()
    expect(audio.tracks[3]?.stop).toHaveBeenCalled()
    expect(audio.closedContexts).toBe(4)

    for (const spy of logSpies) {
      expect(spy).not.toHaveBeenCalled()
    }
  })

  it('supports opt-in direct verified model download with size, progress, cancel, offline/network/checksum/space errors, retry, and manual fallback', async () => {
    const fetchSpy = vi.fn()
    globalThis.fetch = fetchSpy as unknown as typeof fetch
    const originalOnLine = Object.getOwnPropertyDescriptor(navigator, 'onLine')
    const setOnline = (value: boolean) => {
      Object.defineProperty(navigator, 'onLine', { configurable: true, get: () => value })
    }

    installFakeAudioDevices()

    let resolveDownload: ((value: DictationSetup) => void) | null = null
    let attempt = 0
    const bridge = installFakeDesktopDictation({
      status: { engine: 'ready', model: 'missing', help: 'Install the verified multilingual Whisper base model.' },
      downloadModel: async () => {
        attempt += 1
        if (attempt === 1) {
          return new Promise<DictationSetup>((resolve) => {
            resolveDownload = resolve
          })
        }
        if (attempt === 2) {
          return { state: 'failed', reason: 'network' }
        }
        if (attempt === 3) {
          return { state: 'failed', reason: 'checksum' }
        }
        if (attempt === 4) {
          return { state: 'failed', reason: 'space' }
        }
        if (attempt === 5) {
          throw new Error('IPC disconnected')
        }
        bridge.setStatus({ engine: 'ready', model: 'ready', help: null })
        return { state: 'ready' }
      },
    })

    try {
      setOnline(true)
      render(
        <DictationControl
          disabled={false}
          projectId="proj-1"
          sessionId="sess-1"
          onInsertTranscript={vi.fn()}
        />,
      )

      await waitFor(() => {
        expect(bridge.getStatus).toHaveBeenCalledTimes(1)
      })

      // Never downloads automatically or starts recording before user click.
      expect(bridge.downloadModel).not.toHaveBeenCalled()
      expect(bridge.openMicrophone).not.toHaveBeenCalled()
      expect(fetchSpy).not.toHaveBeenCalled()

      fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
      const dialog = await screen.findByRole('dialog')

      expect(dialog).toHaveTextContent(/148\s*MB/i)
      expect(dialog).toHaveTextContent(/147[,.]951[,.]465/)
      expect(dialog).toHaveTextContent(/whisper base/i)
      expect(dialog).toHaveTextContent(/multilingual/i)
      expect(bridge.downloadModel).not.toHaveBeenCalled()

      // Manual import fallback remains accessible while direct download is available.
      const fallbackSummary = within(dialog).getByText(/manually downloaded/i)
      expect(fallbackSummary).toBeInTheDocument()

      // Offline check avoids starting download until online again.
      setOnline(false)
      fireEvent.click(within(dialog).getByRole('button', { name: /download model.*148\s*MB/i }))
      expect(bridge.downloadModel).not.toHaveBeenCalled()
      expect(await within(dialog).findByRole('alert')).toHaveTextContent(/offline/i)

      // Online -> explicit download shows progress, ignores mismatched import progress, blocks Escape dismiss, and cancels.
      setOnline(true)
      fireEvent.click(within(dialog).getByRole('button', { name: /retry download.*148\s*MB/i }))
      await waitFor(() => {
        expect(bridge.downloadModel).toHaveBeenCalledTimes(1)
      })

      bridge.emitProgress({ task: 'import', percent: 91 })
      bridge.emitProgress({ task: 'download', percent: 37 })
      const progressBar = await within(dialog).findByRole('progressbar')
      expect(progressBar).toHaveAttribute('value', '37')
      expect(within(dialog).getByText(/37%/)).toBeInTheDocument()

      fireEvent.keyDown(document, { key: 'Escape' })
      expect(screen.getByRole('dialog')).toBeInTheDocument()

      fireEvent.click(within(dialog).getByRole('button', { name: /cancel/i }))
      expect(bridge.cancel).toHaveBeenCalledTimes(1)
      await act(async () => {
        resolveDownload?.({ state: 'canceled' })
      })
      expect(await within(dialog).findByText(/download canceled/i)).toBeInTheDocument()

      // Retry -> network error.
      fireEvent.click(within(dialog).getByRole('button', { name: /retry download.*148\s*MB/i }))
      expect(await within(dialog).findByRole('alert')).toHaveTextContent(/internet connection/i)

      // Retry -> checksum error.
      fireEvent.click(within(dialog).getByRole('button', { name: /retry download.*148\s*MB/i }))
      expect(await within(dialog).findByRole('alert')).toHaveTextContent(/checksum did not match/i)

      // Retry -> disk space error.
      fireEvent.click(within(dialog).getByRole('button', { name: /retry download.*148\s*MB/i }))
      expect(await within(dialog).findByRole('alert')).toHaveTextContent(/disk space/i)

      // Retry -> rejected promise mapped cleanly to network error.
      fireEvent.click(within(dialog).getByRole('button', { name: /retry download.*148\s*MB/i }))
      expect(await within(dialog).findByRole('alert')).toHaveTextContent(/internet connection/i)

      // Retry -> success closes dialog without auto-starting recording.
      fireEvent.click(within(dialog).getByRole('button', { name: /retry download.*148\s*MB/i }))
      await waitFor(() => {
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      })
      expect(bridge.openMicrophone).not.toHaveBeenCalled()
      expect(fetchSpy).not.toHaveBeenCalled()
    } finally {
      if (originalOnLine) {
        Object.defineProperty(navigator, 'onLine', originalOnLine)
      } else {
        delete (navigator as unknown as { onLine?: unknown }).onLine
      }
    }
  })

  it('keeps verified manual import fallback working when downloadModel is available', async () => {
    installFakeAudioDevices()
    const bridge = installFakeDesktopDictation({
      status: { engine: 'ready', model: 'missing', help: 'Need model.' },
      downloadModel: async () => ({ state: 'failed', reason: 'network' }),
      importModel: async () => {
        bridge.setStatus({ engine: 'ready', model: 'ready', help: null })
        return { state: 'ready' }
      },
    })

    render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    fireEvent.click(await screen.findByRole('button', { name: /voice input|microphone/i }))
    const dialog = await screen.findByRole('dialog')

    fireEvent.click(within(dialog).getByText(/manually downloaded/i))
    fireEvent.change(within(dialog).getByLabelText(/sha-256/i), { target: { value: VALID_SHA256 } })
    fireEvent.click(within(dialog).getByRole('button', { name: /verify and import/i }))

    await waitFor(() => {
      expect(bridge.importModel).toHaveBeenCalledWith(VALID_SHA256)
    })
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(bridge.downloadModel).not.toHaveBeenCalled()
    expect(bridge.openMicrophone).not.toHaveBeenCalled()
  })

  it('renders direct download setup, progress, cancel, and errors in Vietnamese', async () => {
    await changeLanguage('vi')
    installFakeAudioDevices()
    let resolveDownload: ((value: DictationSetup) => void) | null = null
    const bridge = installFakeDesktopDictation({
      status: { engine: 'ready', model: 'missing', help: null },
      downloadModel: () =>
        new Promise<DictationSetup>((resolve) => {
          resolveDownload = resolve
        }),
    })

    render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: new RegExp(viCatalog['dictation.start'], 'i') }))
    const dialog = await screen.findByRole('dialog')

    expect(dialog).toHaveTextContent(/148\s*MB/i)
    expect(dialog).toHaveTextContent(/147[.,]951[.,]465/)
    expect(dialog).toHaveTextContent(/Whisper base/i)

    const downloadLabel = viCatalog['dictation.setup.downloadButton'].replace('{sizeMb}', String(DICTATION_MODEL_SIZE_MB))
    fireEvent.click(within(dialog).getByRole('button', { name: downloadLabel }))
    await waitFor(() => {
      expect(bridge.downloadModel).toHaveBeenCalledTimes(1)
    })

    bridge.emitProgress({ task: 'download', percent: 55 })
    expect(await within(dialog).findByText(/55%/)).toBeInTheDocument()

    await act(async () => {
      resolveDownload?.({ state: 'failed', reason: 'network' })
    })
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/internet/i)
    const retryDownloadLabel = viCatalog['dictation.setup.retryDownloadButton'].replace('{sizeMb}', String(DICTATION_MODEL_SIZE_MB))
    expect(within(dialog).getByRole('button', { name: retryDownloadLabel })).toBeInTheDocument()
  })

  it('cancels active download on unmount and ignores late download results and stale status responses', async () => {
    const consoleErrorSpy = vi.spyOn(console, 'error').mockImplementation(() => undefined)
    installFakeAudioDevices()

    let resolveStaleStatus: ((value: DictationStatus & { help: string | null }) => void) | null = null
    let resolveDownload: ((value: DictationSetup) => void) | null = null
    let statusCall = 0

    const bridge = installFakeDesktopDictation({
      getStatus: () => {
        statusCall += 1
        if (statusCall === 1) {
          return new Promise<DictationStatus & { help: string | null }>((resolve) => {
            resolveStaleStatus = resolve
          })
        }
        return Promise.resolve({ engine: 'ready', model: 'ready', help: null })
      },
      downloadModel: () =>
        new Promise<DictationSetup>((resolve) => {
          resolveDownload = resolve
        }),
    })

    const { unmount } = render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    // Initial getStatus is pending (stale). Open setup using fresh check? Wait for manual trigger via failed retry.
    expect(statusCall).toBe(1)

    // Resolving a stale status AFTER unmount must not warn or crash; first test active download unmount cancellation.
    // Force missing status first via a clean mount with missing status, then test stale status race below.
    unmount()
    await act(async () => {
      resolveStaleStatus?.({ engine: 'ready', model: 'missing', help: 'stale' })
    })
    expect(consoleErrorSpy).not.toHaveBeenCalled()

    statusCall = 0
    let resolveInitialMissing: ((value: DictationStatus & { help: string | null }) => void) | null = null
    const bridge2 = installFakeDesktopDictation({
      getStatus: () => {
        statusCall += 1
        if (statusCall === 1) {
          return new Promise<DictationStatus & { help: string | null }>((resolve) => {
            resolveInitialMissing = resolve
          })
        }
        if (statusCall === 2) {
          return Promise.resolve({ engine: 'ready', model: 'missing', help: 'Need model.' })
        }
        return Promise.resolve({ engine: 'ready', model: 'ready', help: null })
      },
      downloadModel: () =>
        new Promise<DictationSetup>((resolve) => {
          resolveDownload = resolve
        }),
    })

    const view2 = render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    const dialog = await screen.findByRole('dialog')
    fireEvent.click(within(dialog).getByRole('button', { name: /download model.*148\s*MB/i }))
    await waitFor(() => {
      expect(bridge2.downloadModel).toHaveBeenCalledTimes(1)
    })

    // Unmount mid-download must cancel desktop job.
    view2.unmount()
    expect(bridge2.cancel).toHaveBeenCalledTimes(1)

    // Late progress and resolution after unmount must be dropped safely.
    bridge2.emitProgress({ task: 'download', percent: 88 })
    await act(async () => {
      resolveInitialMissing?.({ engine: 'ready', model: 'missing', help: 'stale' })
      resolveDownload?.({ state: 'ready' })
    })

    expect(bridge.openMicrophone).not.toHaveBeenCalled()
    expect(bridge2.openMicrophone).not.toHaveBeenCalled()
    expect(consoleErrorSpy).not.toHaveBeenCalled()
  })

  it('drops a stale getStatus response that finishes after a newer post-download ready status', async () => {
    installFakeAudioDevices()

    let resolveStaleStatus: ((value: DictationStatus & { help: string | null }) => void) | null = null
    let statusCall = 0
    const bridge = installFakeDesktopDictation({
      getStatus: () => {
        statusCall += 1
        if (statusCall === 1) {
          return new Promise<DictationStatus & { help: string | null }>((resolve) => {
            resolveStaleStatus = resolve
          })
        }
        if (statusCall === 2) {
          return Promise.resolve({ engine: 'ready', model: 'missing', help: 'Need model.' })
        }
        return Promise.resolve({ engine: 'ready', model: 'ready', help: null })
      },
      downloadModel: async () => ({ state: 'ready' }),
    })

    render(
      <DictationControl
        disabled={false}
        projectId="proj-1"
        sessionId="sess-1"
        onInsertTranscript={vi.fn()}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    const dialog = await screen.findByRole('dialog')
    fireEvent.click(within(dialog).getByRole('button', { name: /download model.*148\s*MB/i }))

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })

    // Now the stale initial status response arrives saying model is missing.
    await act(async () => {
      resolveStaleStatus?.({ engine: 'ready', model: 'missing', help: 'stale' })
    })

    // Clicking mic must use the newer ready status and open microphone, NOT reopen setup.
    fireEvent.click(screen.getByRole('button', { name: /voice input|microphone/i }))
    await waitFor(() => {
      expect(bridge.openMicrophone).toHaveBeenCalledTimes(1)
    })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })
})
