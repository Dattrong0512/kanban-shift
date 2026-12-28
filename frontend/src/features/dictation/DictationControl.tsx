import { Suspense, useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Loader2, Mic, Square, X } from 'lucide-react'
import { preloadable } from '../../lib/preloadable'
import {
  DICTATION_MAX_SECONDS,
  getDesktopDictation,
  supportsModelDownload,
  type DesktopDictation,
  type DictationResult,
  type DictationSetup,
  type DictationStatus,
} from './dictationContract'
import type { DictationSetupKind, DictationSetupMessage, DictationSetupTask } from './DictationSetupPanel'
import { useDictationT, type DictationKey } from './dictationText'
import { startMicrophoneCapture, supportsAudioCapture, type MicrophoneCaptureHandle } from './microphoneCapture'
import { levelToStep, WAVEFORM_BAR_COUNT } from './pcm'
import './dictation.css'

const DictationSetupPanel = preloadable(() => import('./DictationSetupPanel').then((m) => ({ default: m.DictationSetupPanel })))

export interface DictationControlProps {
  disabled: boolean
  projectId: string
  sessionId: string | null
  onInsertTranscript: (text: string, expectedSessionId?: string | null) => void
  onRecordingChange?: (recording: boolean) => void
}

type DictationPhase = 'idle' | 'checking' | 'recording' | 'transcribing'

function initialBars(): number[] {
  return new Array<number>(WAVEFORM_BAR_COUNT).fill(0)
}

function resultFailureKey(reason: Extract<DictationResult, { state: 'failed' }>['reason']): DictationKey {
  switch (reason) {
    case 'busy':
      return 'dictation.error.busy'
    case 'audio':
      return 'dictation.error.audio'
    case 'setup':
      return 'dictation.error.setup'
    case 'engine':
      return 'dictation.error.engine'
  }
}

function setupFailureKey(reason: Extract<DictationSetup, { state: 'failed' }>['reason']): DictationKey {
  switch (reason) {
    case 'busy':
      return 'dictation.setup.error.busy'
    case 'checksum':
      return 'dictation.setup.error.checksum'
    case 'format':
      return 'dictation.setup.error.format'
    case 'language':
      return 'dictation.setup.error.language'
    case 'space':
      return 'dictation.setup.error.space'
    case 'file':
      return 'dictation.setup.error.file'
    case 'network':
      return 'dictation.setup.error.network'
  }
}

/**
 * Local-only microphone dictation control wired to window.kanbanshiftDesktop.dictation.
 * Never uses browser online speech recognition, never downloads models silently,
 * never submits the chat draft, and never logs audio or transcript text.
 */
export function DictationControl({
  disabled,
  projectId,
  sessionId,
  onInsertTranscript,
  onRecordingChange,
}: DictationControlProps) {
  const { language, t } = useDictationT()
  const scopeKey = `${projectId}:${sessionId ?? ''}`

  const [phase, setPhase] = useState<DictationPhase>('idle')
  const [status, setStatus] = useState<(DictationStatus & { help: string | null }) | null>(null)
  const [setupKind, setSetupKind] = useState<DictationSetupKind | null>(null)
  const [setupTask, setSetupTask] = useState<DictationSetupTask | null>(null)
  const [transferPercent, setTransferPercent] = useState(0)
  const [transcribePercent, setTranscribePercent] = useState(0)
  const [setupMessage, setSetupMessage] = useState<DictationSetupMessage | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [elapsedSeconds, setElapsedSeconds] = useState(0)
  const [bars, setBars] = useState<number[]>(initialBars)

  const anchorRef = useRef<HTMLDivElement>(null)
  const captureRef = useRef<MicrophoneCaptureHandle | null>(null)
  const phaseRef = useRef<DictationPhase>('idle')
  const setupTaskRef = useRef<DictationSetupTask | null>(null)
  const setupOpIdRef = useRef(0)
  const statusReqIdRef = useRef(0)
  const mountedRef = useRef(true)
  const activeRunIdRef = useRef(0)
  const activeScopeKeyRef = useRef(scopeKey)
  const prevScopeKeyRef = useRef(scopeKey)
  const languageRef = useRef(language)
  const onInsertRef = useRef(onInsertTranscript)
  const onRecordingChangeRef = useRef(onRecordingChange)
  const statusRef = useRef(status)

  useEffect(() => {
    phaseRef.current = phase
  }, [phase])

  useEffect(() => {
    setupTaskRef.current = setupTask
  }, [setupTask])

  useEffect(() => {
    languageRef.current = language
  }, [language])

  useEffect(() => {
    onInsertRef.current = onInsertTranscript
  }, [onInsertTranscript])

  useEffect(() => {
    onRecordingChangeRef.current = onRecordingChange
  }, [onRecordingChange])

  useEffect(() => {
    statusRef.current = status
  }, [status])

  useEffect(() => {
    activeScopeKeyRef.current = scopeKey
  }, [scopeKey])

  const setRecordingFlag = useCallback((active: boolean) => {
    onRecordingChangeRef.current?.(active)
  }, [])

  const abortActiveCapture = useCallback((cancelDesktop: boolean, clearNotice: boolean) => {
    activeRunIdRef.current += 1
    const capture = captureRef.current
    captureRef.current = null
    capture?.dispose()

    if (cancelDesktop) {
      const bridge = getDesktopDictation()
      if (bridge) {
        void bridge.cancel().catch(() => undefined)
      }
    }

    if (mountedRef.current) {
      setPhase('idle')
      setElapsedSeconds(0)
      setTranscribePercent(0)
      setBars(initialBars())
      if (clearNotice) {
        setNotice(null)
      }
    }

    phaseRef.current = 'idle'
    setRecordingFlag(false)
  }, [setRecordingFlag])

  const refreshStatus = useCallback(async (bridge: DesktopDictation) => {
    const reqId = statusReqIdRef.current + 1
    statusReqIdRef.current = reqId
    try {
      const next = await bridge.getStatus()
      if (mountedRef.current && reqId === statusReqIdRef.current) {
        setStatus(next)
        statusRef.current = next
      }
      return reqId === statusReqIdRef.current ? next : null
    } catch {
      return null
    }
  }, [])

  // Prefetch local status once when desktop bridge is present (no network, no mic access).
  useEffect(() => {
    const bridge = getDesktopDictation()
    if (!bridge) {
      return undefined
    }

    let cancelled = false
    const reqId = statusReqIdRef.current + 1
    statusReqIdRef.current = reqId
    bridge
      .getStatus()
      .then((next) => {
        if (!cancelled && mountedRef.current && reqId === statusReqIdRef.current) {
          setStatus(next)
          statusRef.current = next
        }
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [])

  // Subscribe to progress updates from the desktop dictation bridge.
  useEffect(() => {
    const bridge = getDesktopDictation()
    if (!bridge) {
      return undefined
    }

    return bridge.onProgress((progress) => {
      if (!mountedRef.current) {
        return
      }

      const percent = Number.isFinite(progress.percent)
        ? Math.max(0, Math.min(100, Math.floor(progress.percent)))
        : 0

      if (progress.task === 'import' && setupTaskRef.current === 'import') {
        setTransferPercent(percent)
      } else if (progress.task === 'download' && setupTaskRef.current === 'download') {
        setTransferPercent(percent)
      } else if (progress.task === 'transcribe' && phaseRef.current === 'transcribing') {
        setTranscribePercent(percent)
      }
    })
  }, [])

  // Cancel active recording/transcription whenever projectId or sessionId changes (MIC-03).
  useEffect(() => {
    if (prevScopeKeyRef.current === scopeKey) {
      return
    }

    prevScopeKeyRef.current = scopeKey
    activeScopeKeyRef.current = scopeKey

    if (phaseRef.current === 'recording' || phaseRef.current === 'transcribing' || phaseRef.current === 'checking') {
      abortActiveCapture(true, true)
    }
  }, [scopeKey, abortActiveCapture])

  // Clean up on unmount (MIC-03).
  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
      setupOpIdRef.current += 1
      statusReqIdRef.current += 1
      const shouldCancelDesktop =
        phaseRef.current === 'recording' ||
        phaseRef.current === 'transcribing' ||
        setupTaskRef.current !== null
      setupTaskRef.current = null
      abortActiveCapture(shouldCancelDesktop, false)
    }
  }, [abortActiveCapture])

  // Close popovers on Escape (except while a model download or import is running).
  useEffect(() => {
    if (!setupKind && !notice) {
      return undefined
    }

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        if (setupTaskRef.current === null) {
          setSetupKind(null)
        }
        setNotice(null)
      }
    }

    document.addEventListener('keydown', handleKeyDown)
    return () => {
      document.removeEventListener('keydown', handleKeyDown)
    }
  }, [setupKind, notice])

  const finishAndTranscribe = useCallback(async (runId: number, expectedScopeKey: string, expectedSessionId: string | null) => {
    const capture = captureRef.current

    if (!capture || activeRunIdRef.current !== runId) {
      return
    }

    captureRef.current = null
    phaseRef.current = 'transcribing'
    setPhase('transcribing')
    setTranscribePercent(0)

    const pcm = await capture.stop()

    if (!mountedRef.current || activeRunIdRef.current !== runId || activeScopeKeyRef.current !== expectedScopeKey) {
      setRecordingFlag(false)
      return
    }

    if (pcm.byteLength === 0) {
      phaseRef.current = 'idle'
      setPhase('idle')
      setBars(initialBars())
      setElapsedSeconds(0)
      setNotice(t('dictation.error.empty'))
      setRecordingFlag(false)
      return
    }

    const bridge = getDesktopDictation()

    if (!bridge) {
      phaseRef.current = 'idle'
      setPhase('idle')
      setSetupKind('unsupported-desktop')
      setRecordingFlag(false)
      return
    }

    try {
      const result = await bridge.transcribe(pcm, languageRef.current)

      if (!mountedRef.current || activeRunIdRef.current !== runId || activeScopeKeyRef.current !== expectedScopeKey) {
        return
      }

      if (result.state === 'done') {
        if (typeof result.text === 'string' && result.text.trim().length > 0) {
          onInsertRef.current(result.text, expectedSessionId)
        } else {
          setNotice(t('dictation.error.empty'))
        }
      } else if (result.state === 'empty') {
        setNotice(t('dictation.error.empty'))
      } else if (result.state === 'failed') {
        setNotice(t(resultFailureKey(result.reason)))
        if (result.reason === 'setup') {
          const refreshed = await refreshStatus(bridge)
          if (mountedRef.current && refreshed && (refreshed.engine === 'missing' || refreshed.model === 'missing')) {
            setSetupKind('status')
          }
        }
      }
    } catch {
      if (mountedRef.current && activeRunIdRef.current === runId && activeScopeKeyRef.current === expectedScopeKey) {
        setNotice(t('dictation.error.engine'))
      }
    } finally {
      if (mountedRef.current && activeRunIdRef.current === runId) {
        phaseRef.current = 'idle'
        setPhase('idle')
        setTranscribePercent(0)
        setElapsedSeconds(0)
        setBars(initialBars())
        setRecordingFlag(false)
      }
    }
  }, [refreshStatus, setRecordingFlag, t])

  const startRecording = useCallback(async (bridge: DesktopDictation) => {
    const runId = activeRunIdRef.current + 1
    activeRunIdRef.current = runId
    const expectedScopeKey = activeScopeKeyRef.current
    const expectedSessionId = sessionId

    setNotice(null)
    setSetupKind(null)
    phaseRef.current = 'checking'
    setPhase('checking')

    let access
    try {
      access = await bridge.openMicrophone()
    } catch {
      if (mountedRef.current && activeRunIdRef.current === runId) {
        phaseRef.current = 'idle'
        setPhase('idle')
        setNotice(t('dictation.error.captureFailed'))
      }
      return
    }

    if (!mountedRef.current || activeRunIdRef.current !== runId || activeScopeKeyRef.current !== expectedScopeKey) {
      return
    }

    if (access === 'denied') {
      phaseRef.current = 'idle'
      setPhase('idle')
      setNotice(t('dictation.error.denied'))
      return
    }

    if (access === 'click') {
      phaseRef.current = 'idle'
      setPhase('idle')
      setNotice(t('dictation.error.clickAgain'))
      return
    }

    try {
      const handle = await startMicrophoneCapture({
        onLevel: (level) => {
          if (!mountedRef.current || activeRunIdRef.current !== runId) {
            return
          }

          const step = levelToStep(level)
          setBars((prev) => [...prev.slice(1), step])
        },
        onElapsed: (seconds) => {
          if (!mountedRef.current || activeRunIdRef.current !== runId) {
            return
          }

          setElapsedSeconds(seconds)
        },
        onEnded: () => {
          if (!mountedRef.current || activeRunIdRef.current !== runId) {
            return
          }

          abortActiveCapture(true, false)
          setNotice(t('dictation.error.disconnected'))
        },
        onPermissionLost: () => {
          if (!mountedRef.current || activeRunIdRef.current !== runId) {
            return
          }

          abortActiveCapture(true, false)
          setNotice(t('dictation.error.permissionLost'))
        },
        onMaxDuration: () => {
          if (!mountedRef.current || activeRunIdRef.current !== runId) {
            return
          }

          void finishAndTranscribe(runId, expectedScopeKey, expectedSessionId)
        },
      })

      if (!mountedRef.current || activeRunIdRef.current !== runId || activeScopeKeyRef.current !== expectedScopeKey) {
        handle.dispose()
        return
      }

      captureRef.current = handle
      phaseRef.current = 'recording'
      setPhase('recording')
      setElapsedSeconds(0)
      setBars(initialBars())
      setRecordingFlag(true)
    } catch (error: unknown) {
      if (!mountedRef.current || activeRunIdRef.current !== runId) {
        return
      }

      phaseRef.current = 'idle'
      setPhase('idle')
      setRecordingFlag(false)
      const isDenied =
        error instanceof DOMException && (error.name === 'NotAllowedError' || error.name === 'PermissionDeniedError')
      setNotice(t(isDenied ? 'dictation.error.denied' : 'dictation.error.captureFailed'))
    }
  }, [abortActiveCapture, finishAndTranscribe, sessionId, setRecordingFlag, t])

  const handleMicClick = async () => {
    if (disabled) {
      return
    }

    setNotice(null)
    const bridge = getDesktopDictation()

    if (!bridge) {
      setSetupKind('unsupported-desktop')
      return
    }

    if (!supportsAudioCapture()) {
      setSetupKind('unsupported-audio')
      return
    }

    const cached = statusRef.current

    if (cached && cached.engine === 'ready' && cached.model === 'ready') {
      await startRecording(bridge)
      return
    }

    const expectedScopeKey = activeScopeKeyRef.current
    const expectedOpId = setupOpIdRef.current
    const fresh = await refreshStatus(bridge)

    if (!mountedRef.current || activeScopeKeyRef.current !== expectedScopeKey || setupOpIdRef.current !== expectedOpId) {
      return
    }

    if (!fresh || fresh.engine === 'missing' || fresh.model === 'missing') {
      setSetupMessage(null)
      setSetupKind('status')
      return
    }

    await startRecording(bridge)
  }

  const runSetupTask = async (
    bridge: DesktopDictation,
    task: DictationSetupTask,
    action: () => Promise<DictationSetup>,
    fallbackErrorKey: DictationKey,
    canceledKey: DictationKey,
  ) => {
    if (setupTaskRef.current !== null) {
      return
    }

    const opId = setupOpIdRef.current + 1
    setupOpIdRef.current = opId
    setupTaskRef.current = task
    setSetupTask(task)
    setTransferPercent(0)
    setSetupMessage(null)

    try {
      const result = await action()

      if (!mountedRef.current || setupOpIdRef.current !== opId) {
        return
      }

      if (result.state === 'canceled') {
        setSetupMessage({ task, tone: 'neutral', text: t(canceledKey) })
      } else if (result.state === 'failed') {
        setSetupMessage({ task, tone: 'error', text: t(setupFailureKey(result.reason)) })
      } else if (result.state === 'ready') {
        const refreshed = await refreshStatus(bridge)
        if (
          mountedRef.current &&
          setupOpIdRef.current === opId &&
          refreshed &&
          refreshed.engine === 'ready' &&
          refreshed.model === 'ready'
        ) {
          setSetupKind(null)
          setSetupMessage(null)
        }
      }
    } catch {
      if (mountedRef.current && setupOpIdRef.current === opId) {
        setSetupMessage({ task, tone: 'error', text: t(fallbackErrorKey) })
      }
    } finally {
      if (setupOpIdRef.current === opId) {
        setupTaskRef.current = null
        if (mountedRef.current) {
          setSetupTask(null)
          setTransferPercent(0)
        }
      }
    }
  }

  const handleDownloadModel = async () => {
    const bridge = getDesktopDictation()

    if (!bridge || !supportsModelDownload(bridge) || setupTaskRef.current !== null) {
      return
    }

    if (typeof navigator !== 'undefined' && navigator.onLine === false) {
      setSetupMessage({ task: 'download', tone: 'error', text: t('dictation.setup.error.offline') })
      return
    }

    await runSetupTask(
      bridge,
      'download',
      () => bridge.downloadModel(),
      'dictation.setup.error.network',
      'dictation.setup.downloadCanceled',
    )
  }

  const handleImportModel = async (sha256: string) => {
    const bridge = getDesktopDictation()

    if (!bridge || setupTaskRef.current !== null) {
      return
    }

    await runSetupTask(
      bridge,
      'import',
      () => bridge.importModel(sha256),
      'dictation.setup.error.file',
      'dictation.setup.canceled',
    )
  }

  const handleCancelSetup = () => {
    const bridge = getDesktopDictation()
    if (bridge) {
      void bridge.cancel().catch(() => undefined)
    }
  }

  const handleRetryCheck = async () => {
    const bridge = getDesktopDictation()
    if (!bridge) {
      return
    }

    const refreshed = await refreshStatus(bridge)
    if (mountedRef.current && refreshed && refreshed.engine === 'ready' && refreshed.model === 'ready') {
      setSetupKind(null)
      setSetupMessage(null)
    }
  }

  const handleStopClick = () => {
    void finishAndTranscribe(activeRunIdRef.current, activeScopeKeyRef.current, sessionId)
  }

  const handleCancelClick = () => {
    abortActiveCapture(true, true)
  }

  if (phase === 'recording') {
    return (
      <div ref={anchorRef} className="dictation-anchor">
        <div className="dictation-active-bar" role="status" aria-live="polite">
          <div
            data-testid="dictation-waveform"
            aria-hidden="true"
            className="dictation-waveform"
          >
            {bars.map((step, index) => (
              <span
                key={index}
                data-active={step > 0 ? 'true' : 'false'}
                className={`dictation-wave-bar dictation-wave-bar-${step}`}
              />
            ))}
          </div>
          <span className="sr-only">
            {t('dictation.recording', { seconds: elapsedSeconds, maxSeconds: DICTATION_MAX_SECONDS })}
          </span>
          <button
            type="button"
            aria-label={t('dictation.stop')}
            onClick={handleStopClick}
            className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md bg-primary text-primary-foreground transition-colors duration-150"
          >
            <Square aria-hidden="true" className="size-3 fill-current" />
          </button>
          <button
            type="button"
            aria-label={t('dictation.cancel')}
            onClick={handleCancelClick}
            className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground"
          >
            <X aria-hidden="true" className="size-3.5" />
          </button>
        </div>
      </div>
    )
  }

  if (phase === 'transcribing') {
    return (
      <div ref={anchorRef} className="dictation-anchor">
        <div className="dictation-active-bar" role="status" aria-live="polite">
          <Loader2 aria-hidden="true" className="size-3.5 shrink-0 animate-spin text-primary motion-reduce:animate-none" />
          <span className="text-meta text-foreground">
            {t('dictation.transcribing', { percent: transcribePercent })}
          </span>
          <button
            type="button"
            aria-label={t('dictation.cancel')}
            onClick={handleCancelClick}
            className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground"
          >
            <X aria-hidden="true" className="size-3.5" />
          </button>
        </div>
      </div>
    )
  }

  const desktopBridge = setupKind ? getDesktopDictation() : null
  const canDownload = desktopBridge !== null && supportsModelDownload(desktopBridge)

  return (
    <div ref={anchorRef} className="dictation-anchor">
      <button
        type="button"
        aria-label={t('dictation.start')}
        aria-expanded={setupKind !== null}
        disabled={disabled || phase === 'checking'}
        onClick={() => void handleMicClick()}
        className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground disabled:cursor-not-allowed disabled:opacity-50"
      >
        {phase === 'checking' ? (
          <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
        ) : (
          <Mic aria-hidden="true" className="size-3.5" />
        )}
      </button>

      {setupKind && (
        <Suspense fallback={null}>
          <DictationSetupPanel
            kind={setupKind}
            status={status}
            canDownload={canDownload}
            setupTask={setupTask}
            transferPercent={transferPercent}
            setupMessage={setupMessage}
            onDownload={() => void handleDownloadModel()}
            onImport={(sha256) => void handleImportModel(sha256)}
            onCancelSetup={handleCancelSetup}
            onRetryCheck={() => void handleRetryCheck()}
            onClose={() => {
              if (setupTaskRef.current === null) {
                setSetupKind(null)
                setSetupMessage(null)
              }
            }}
          />
        </Suspense>
      )}

      {!setupKind && notice && (
        <div role="status" className="dictation-notice-popover flex items-start justify-between gap-2 text-meta">
          <div className="flex min-w-0 items-start gap-1.5 text-foreground">
            <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
            <span>{notice}</span>
          </div>
          <button
            type="button"
            aria-label={t('dictation.close')}
            onClick={() => setNotice(null)}
            className="inline-flex size-5 shrink-0 cursor-pointer items-center justify-center rounded-md text-muted-foreground hover:bg-shell-hover hover:text-foreground"
          >
            <X aria-hidden="true" className="size-3" />
          </button>
        </div>
      )}
    </div>
  )
}
