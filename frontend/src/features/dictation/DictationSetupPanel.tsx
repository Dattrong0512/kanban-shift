import { useId, useState, type FormEvent } from 'react'
import { AlertTriangle, CheckCircle2, Download, Info, ShieldCheck, X, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import {
  DICTATION_MODEL_BYTES,
  DICTATION_MODEL_SIZE_MB,
  isValidSha256,
  normalizeSha256,
  type DictationSetup,
  type DictationStatus,
} from './dictationContract'
import { useDictationT, type DictationKey } from './dictationText'

export type DictationSetupKind = 'unsupported-desktop' | 'unsupported-audio' | 'status'
export type DictationSetupTask = 'import' | 'download'

export interface DictationSetupMessage {
  task: DictationSetupTask
  tone: 'neutral' | 'error'
  text: string
}

export interface DictationSetupPanelProps {
  kind: DictationSetupKind
  status: (DictationStatus & { help: string | null }) | null
  canDownload: boolean
  setupTask: DictationSetupTask | null
  transferPercent: number
  setupMessage: DictationSetupMessage | null
  onDownload: () => void
  onImport: (sha256: string) => void
  onCancelSetup: () => void
  onRetryCheck: () => void
  onClose: () => void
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

export function getSetupFailureKey(reason: Extract<DictationSetup, { state: 'failed' }>['reason']): DictationKey {
  return setupFailureKey(reason)
}

function renderStatusMessage(message: DictationSetupMessage) {
  return (
    <div
      role={message.tone === 'error' ? 'alert' : 'status'}
      className={`flex items-start gap-1.5 text-meta ${
        message.tone === 'error' ? 'text-danger' : 'text-muted-foreground'
      }`}
    >
      {message.tone === 'error' ? (
        <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
      ) : (
        <CheckCircle2 aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
      )}
      <span>{message.text}</span>
    </div>
  )
}

export function DictationSetupPanel({
  kind,
  status,
  canDownload,
  setupTask,
  transferPercent,
  setupMessage,
  onDownload,
  onImport,
  onCancelSetup,
  onRetryCheck,
  onClose,
}: DictationSetupPanelProps) {
  const { language, t } = useDictationT()
  const checksumId = useId()
  const [checksum, setChecksum] = useState('')
  const [validationError, setValidationError] = useState<string | null>(null)
  const [manualOpen, setManualOpen] = useState(false)

  const busy = setupTask !== null
  const downloading = setupTask === 'download'
  const importing = setupTask === 'import'
  const clampedPercent = Math.max(0, Math.min(100, transferPercent))
  const formattedBytes = new Intl.NumberFormat(language === 'vi' ? 'vi-VN' : 'en-US').format(DICTATION_MODEL_BYTES)
  const downloadMessage = setupMessage?.task === 'download' ? setupMessage : null
  const importMessage = setupMessage?.task === 'import' ? setupMessage : null
  const showManualFormOpen = manualOpen || importing || importMessage !== null

  const handleSubmit = (event: FormEvent) => {
    event.preventDefault()

    if (busy) {
      return
    }

    const normalized = normalizeSha256(checksum)

    if (!isValidSha256(normalized)) {
      setValidationError(t('dictation.setup.checksumInvalid'))
      return
    }

    setValidationError(null)
    onImport(normalized)
  }

  const engineMissing = kind === 'status' && status?.engine === 'missing'
  const modelMissing = kind === 'status' && status?.engine === 'ready' && status?.model === 'missing'

  const manualImportForm = (
    <form onSubmit={handleSubmit} className="flex flex-col gap-2.5">
      {!canDownload && (
        <p className="text-meta text-muted-foreground">{t('dictation.setup.noSilentDownload')}</p>
      )}

      <div className="flex flex-col gap-1">
        <label htmlFor={checksumId} className="text-meta font-medium text-foreground">
          {t('dictation.setup.checksumLabel')}
        </label>
        <input
          id={checksumId}
          type="text"
          autoComplete="off"
          spellCheck={false}
          disabled={busy}
          placeholder={t('dictation.setup.checksumPlaceholder')}
          value={checksum}
          onChange={(event) => {
            setChecksum(event.target.value)
            if (validationError) {
              setValidationError(null)
            }
          }}
          className="dictation-input text-code"
        />
      </div>

      {validationError && (
        <div role="alert" className="flex items-start gap-1.5 text-meta text-danger">
          <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
          <span>{validationError}</span>
        </div>
      )}

      {importing && (
        <div className="flex flex-col gap-1">
          <div className="flex items-center justify-between text-meta text-muted-foreground">
            <span>{t('dictation.setup.importing', { percent: clampedPercent })}</span>
          </div>
          <progress
            className="dictation-progress"
            max={100}
            value={clampedPercent}
            aria-label={t('dictation.setup.importing', { percent: clampedPercent })}
          />
        </div>
      )}

      {importMessage && renderStatusMessage(importMessage)}

      <div className="flex items-center justify-end gap-2">
        {importing ? (
          <Button variant="secondary" type="button" onClick={onCancelSetup}>
            {t('dictation.cancel')}
          </Button>
        ) : (
          <Button variant={canDownload ? 'secondary' : 'primary'} type="submit" disabled={busy}>
            {t('dictation.setup.importButton')}
          </Button>
        )}
      </div>
    </form>
  )

  return (
    <div
      role="dialog"
      aria-label={t('dictation.setup.title')}
      className="dictation-popover flex flex-col gap-2.5 text-ui"
    >
      <div className="flex items-start justify-between gap-2">
        <div className="flex min-w-0 items-center gap-1.5 font-medium text-foreground">
          <ShieldCheck aria-hidden="true" className="size-4 shrink-0 text-primary" />
          <span className="truncate">{t('dictation.setup.title')}</span>
        </div>
        <button
          type="button"
          aria-label={t('dictation.close')}
          onClick={onClose}
          disabled={busy}
          className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground disabled:cursor-not-allowed disabled:opacity-50"
        >
          <X aria-hidden="true" className="size-3.5" />
        </button>
      </div>

      {kind === 'unsupported-desktop' && (
        <div className="flex items-start gap-2 text-meta text-muted-foreground">
          <Info aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
          <span>{t('dictation.unsupported.desktop')}</span>
        </div>
      )}

      {kind === 'unsupported-audio' && (
        <div className="flex items-start gap-2 text-meta text-muted-foreground">
          <Info aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
          <span>{t('dictation.unsupported.audio')}</span>
        </div>
      )}

      {engineMissing && (
        <div className="flex flex-col gap-2">
          <div className="flex items-start gap-2 rounded-control border border-warning/40 bg-tint-amber px-2.5 py-2 text-meta text-foreground">
            <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
            <span>{status?.help ?? t('dictation.setup.engineMissing')}</span>
          </div>
          <p className="text-meta text-muted-foreground">{t('dictation.localOnly')}</p>
          <div className="flex items-center justify-end gap-2">
            <Button variant="secondary" onClick={onRetryCheck}>
              {t('dictation.retryCheck')}
            </Button>
          </div>
        </div>
      )}

      {modelMissing && (
        <div className="flex flex-col gap-2.5">
          <div className="flex items-start gap-2 rounded-control border border-warning/40 bg-tint-amber px-2.5 py-2 text-meta text-foreground">
            <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
            <span>{status?.help ?? t('dictation.setup.modelMissing')}</span>
          </div>

          {canDownload && (
            <div className="flex flex-col gap-2">
              <p className="text-meta text-muted-foreground">
                {t('dictation.setup.downloadInfo', { sizeMb: DICTATION_MODEL_SIZE_MB, bytes: formattedBytes })}
              </p>

              {downloading && (
                <div className="flex flex-col gap-1">
                  <div className="flex items-center justify-between text-meta text-muted-foreground">
                    <span>{t('dictation.setup.downloading', { percent: clampedPercent })}</span>
                  </div>
                  <progress
                    className="dictation-progress"
                    max={100}
                    value={clampedPercent}
                    aria-label={t('dictation.setup.downloading', { percent: clampedPercent })}
                  />
                </div>
              )}

              {downloadMessage && renderStatusMessage(downloadMessage)}

              <div className="flex items-center justify-end gap-2">
                {downloading ? (
                  <Button variant="secondary" type="button" onClick={onCancelSetup}>
                    {t('dictation.cancel')}
                  </Button>
                ) : (
                  <Button variant="primary" type="button" disabled={busy} onClick={onDownload}>
                    <Download aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>
                      {t(
                        downloadMessage
                          ? 'dictation.setup.retryDownloadButton'
                          : 'dictation.setup.downloadButton',
                        { sizeMb: DICTATION_MODEL_SIZE_MB },
                      )}
                    </span>
                  </Button>
                )}
              </div>

              <details
                className="dictation-divider flex flex-col gap-2"
                open={showManualFormOpen}
                onToggle={(event) => {
                  setManualOpen(event.currentTarget.open)
                }}
              >
                <summary className="dictation-summary text-meta font-medium">
                  {t('dictation.setup.manualFallback')}
                </summary>
                <div className="pt-2">{manualImportForm}</div>
              </details>
            </div>
          )}

          {!canDownload && manualImportForm}

          <p className="text-meta text-muted-foreground">{t('dictation.localOnly')}</p>
        </div>
      )}
    </div>
  )
}
