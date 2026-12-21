import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { AlignLeft, AlertTriangle, Braces, Check, CheckCircle2, Copy, RotateCcw, Save, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip } from '../../shared/ui'
import {
  getCachedManifestSchema,
  loadManifestSchema,
  validateAgainstSchemaDef,
  type JsonSchemaDocument,
  type ManifestSchemaDefName,
} from './agent/manifestSchema'

export interface ProjectJsonEditorProps {
  title: string
  description: string
  hint?: string
  value: unknown
  busy?: boolean
  /** Incremented by parent tabs after form/row/suggestion mutations so the editor discards stale drafts and shows fresh server JSON. */
  syncToken?: number
  onApply: (parsed: unknown) => Promise<void>
  validate?: (parsed: unknown) => string | null
  schemaDef?: ManifestSchemaDefName
  validateWithSchema?: (parsed: unknown, schema: JsonSchemaDocument) => string | null
}

/** Side-by-side container pairing a Project settings card with an on-demand sticky JSON editor hidden behind "Edit JSON" by default. */
export function ProjectSettingsSplit({ children, editor }: { children: ReactNode; editor: ReactNode }) {
  const [jsonOpen, setJsonOpen] = useState(false)

  return (
    <div data-settings-split="" className="@container flex flex-col gap-3">
      <div className={`flex items-center justify-end ${jsonOpen ? '' : 'max-w-[760px]'}`}>
        <Button
          variant="secondary"
          aria-expanded={jsonOpen}
          onClick={() => setJsonOpen((open) => !open)}
          className="h-8 px-3 text-[13px]"
        >
          <Braces aria-hidden="true" className="size-3.5" />
          <span>{jsonOpen ? 'Hide JSON' : 'Edit JSON'}</span>
        </Button>
      </div>
      <div className={jsonOpen ? 'flex flex-col gap-4 @[1060px]:flex-row @[1060px]:items-start' : 'flex flex-col gap-4'}>
        <div className="min-w-0 max-w-[760px] flex-1">{children}</div>
        {jsonOpen && (
          <div className="w-full max-w-[760px] shrink-0 @[1060px]:sticky @[1060px]:top-0 @[1060px]:w-[420px] @[1060px]:max-w-none">{editor}</div>
        )}
      </div>
    </div>
  )
}

/**
 * Reusable Warm Paper live JSON preview and direct editor for Settings -> Project.
 * Syncs with server state automatically unless the user has unsaved local edits.
 */
export function ProjectJsonEditor({
  title,
  description,
  hint,
  value,
  busy = false,
  syncToken,
  onApply,
  validate,
  schemaDef,
  validateWithSchema,
}: ProjectJsonEditorProps) {
  const serverText = useMemo(() => JSON.stringify(value, null, 2), [value])
  const [draft, setDraft] = useState<string | null>(null)
  const [seenSyncToken, setSeenSyncToken] = useState<number | undefined>(syncToken)
  const [applying, setApplying] = useState(false)
  const [applyError, setApplyError] = useState<string | null>(null)
  const [statusMessage, setStatusMessage] = useState<string | null>(null)
  const [copied, setCopied] = useState(false)
  const [manifestSchema, setManifestSchema] = useState<JsonSchemaDocument | null>(() =>
    schemaDef || validateWithSchema ? getCachedManifestSchema() : null,
  )
  const copyTimerRef = useRef<number | null>(null)
  const applyAlertRef = useRef<HTMLParagraphElement>(null)

  if (syncToken !== seenSyncToken) {
    setSeenSyncToken(syncToken)
    setDraft(null)
    setApplyError(null)
    setStatusMessage(null)
  }

  useEffect(() => {
    if (!applyError) {
      return
    }

    const el = applyAlertRef.current

    if (!el) {
      return
    }

    if (typeof el.scrollIntoView === 'function') {
      el.scrollIntoView({ block: 'nearest' })
    }

    el.focus({ preventScroll: true })
  }, [applyError])

  useEffect(() => {
    if (!schemaDef && !validateWithSchema) {
      return undefined
    }

    let active = true

    void loadManifestSchema().then((loaded) => {
      if (active && loaded) {
        setManifestSchema(loaded)
      }
    })

    return () => {
      active = false
    }
  }, [schemaDef, validateWithSchema])

  useEffect(() => {
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }
    }
  }, [])

  const text = draft ?? serverText
  const dirty = draft !== null && draft !== serverText
  const isBusy = busy || applying

  const validation = useMemo<{ ok: true; parsed: unknown } | { ok: false; error: string }>(() => {
    let parsed: unknown

    try {
      parsed = JSON.parse(text)
    } catch (e) {
      const message = e instanceof Error ? e.message : 'Invalid JSON syntax.'
      return { ok: false, error: message }
    }

    if (manifestSchema) {
      if (validateWithSchema) {
        const schemaError = validateWithSchema(parsed, manifestSchema)

        if (schemaError) {
          return { ok: false, error: schemaError }
        }
      } else if (schemaDef) {
        const schemaError = validateAgainstSchemaDef(manifestSchema, schemaDef, parsed)

        if (schemaError) {
          return { ok: false, error: schemaError }
        }
      }
    }

    if (validate) {
      const customError = validate(parsed)

      if (customError) {
        return { ok: false, error: customError }
      }
    }

    return { ok: true, parsed }
  }, [text, validate, manifestSchema, schemaDef, validateWithSchema])

  const handleApply = async () => {
    if (!validation.ok || !dirty || isBusy) {
      return
    }

    setApplying(true)
    setApplyError(null)
    setStatusMessage(null)

    try {
      await onApply(validation.parsed)
      setDraft(null)
      setStatusMessage('Applied')
    } catch (e) {
      const message = e instanceof Error && e.message ? e.message : 'Could not apply JSON changes.'
      setApplyError(message)
    } finally {
      setApplying(false)
    }
  }

  const handleFormat = () => {
    if (!validation.ok || isBusy) {
      return
    }

    const formatted = JSON.stringify(validation.parsed, null, 2)
    setDraft(formatted === serverText ? null : formatted)
    setApplyError(null)
    setStatusMessage(null)
  }

  const handleReset = () => {
    setDraft(null)
    setApplyError(null)
    setStatusMessage(null)
  }

  const handleCopy = async () => {
    try {
      await navigator.clipboard.writeText(text)
      setCopied(true)
      setStatusMessage('Copied')

      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }

      copyTimerRef.current = window.setTimeout(() => {
        setCopied(false)
        copyTimerRef.current = null
      }, 2000)
    } catch {
      setApplyError('Could not copy JSON to the clipboard.')
    }
  }

  const statusChip = !validation.ok ? (
    <Chip tone="danger" icon={XCircle}>
      Invalid JSON
    </Chip>
  ) : dirty ? (
    <Chip tone="warning" icon={AlertTriangle}>
      Unsaved changes
    </Chip>
  ) : (
    <Chip tone="success" icon={CheckCircle2}>
      Synced
    </Chip>
  )

  return (
    <Card as="section" aria-label={title} padding="none">
      <CardHeader className="flex-col items-stretch gap-2">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex min-w-0 items-center gap-2">
            <Braces aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            <CardTitle serif className="truncate">
              {title}
            </CardTitle>
          </div>
          <div className="flex shrink-0 items-center gap-1.5">
            {statusChip}
            <Button variant="icon" aria-label="Copy JSON" title="Copy JSON" onClick={() => void handleCopy()}>
              {copied ? <Check aria-hidden="true" className="size-4 text-success" /> : <Copy aria-hidden="true" className="size-4" />}
            </Button>
          </div>
        </div>
        <p className="text-[13px] text-muted-foreground">{description}</p>
      </CardHeader>

      <div className="flex flex-col gap-3 p-4">
        {hint && <p className="text-[13px] text-muted-foreground">{hint}</p>}

        <textarea
          aria-label={title}
          aria-invalid={!validation.ok || undefined}
          spellCheck={false}
          disabled={isBusy}
          value={text}
          onChange={(e) => {
            const next = e.target.value
            setDraft(next === serverText ? null : next)
            setApplyError(null)
            setStatusMessage(null)
          }}
          className="min-h-[340px] w-full resize-y rounded-input border border-input bg-surface p-3 font-mono text-[12.5px] leading-relaxed text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50"
        />

        {!validation.ok && (
          <p role="alert" className="flex items-start gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>{validation.error}</span>
          </p>
        )}

        {validation.ok && applyError && (
          <p ref={applyAlertRef} tabIndex={-1} role="alert" className="flex items-start gap-1.5 text-[13px] text-danger">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>{applyError}</span>
          </p>
        )}

        {statusMessage && (
          <p role="status" className="flex items-center gap-1.5 text-[13px] text-muted-foreground">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
            <span>{statusMessage}</span>
          </p>
        )}

        <div className="flex flex-wrap items-center gap-2">
          <Button variant="primary" disabled={!validation.ok || !dirty || isBusy} onClick={() => void handleApply()}>
            <Save aria-hidden="true" className="size-4" />
            Apply
          </Button>
          <Button variant="secondary" disabled={!validation.ok || isBusy} onClick={handleFormat}>
            <AlignLeft aria-hidden="true" className="size-4" />
            Format
          </Button>
          <Button variant="secondary" disabled={!dirty || isBusy} onClick={handleReset}>
            <RotateCcw aria-hidden="true" className="size-4" />
            Reset
          </Button>
        </div>
      </div>
    </Card>
  )
}
