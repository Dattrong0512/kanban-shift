import {
  useId,
  useRef,
  useState,
  type ClipboardEvent,
  type DragEvent,
} from 'react'
import {
  AlertTriangle,
  ArrowDown,
  CheckCircle2,
  Clock,
  FolderKanban,
  GitMerge,
  GitPullRequest,
  GitPullRequestArrow,
  ImagePlus,
  Info,
  Loader2,
  RefreshCw,
  RotateCw,
  Trash2,
  XCircle,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { FIELD_INPUT_CLASS, Field } from '../../shared/ui/Field'
import { Markdown } from '../../shared/ui/Markdown'
import { TabPanel, Tabs } from '../../shared/ui/Tabs'
import {
  runPullRequestStep,
  type PullRequestEvidenceItem,
  type PullRequestFlowRequest,
  type PullRequestImageInput,
  type PullRequestPrepare,
  type PullRequestSnapshot,
  type PullRequestStepId,
  type PullRequestStepStatus,
  type UploadedPrImage,
} from './checkoutApi'

const MAX_IMAGES = 10
const MAX_IMAGE_BYTES = 10 * 1024 * 1024

interface AttachedImage {
  localId: string
  fileName: string
  alt: string
  sizeBytes: number
  previewUrl: string
  dataBase64?: string
  evidenceId?: string
  sourceLabel?: string
}

interface StepView {
  id: PullRequestStepId
  label: string
  status: PullRequestStepStatus
  detail?: string | null
  error?: string | null
  errorCode?: string | null
}

interface RecoveryOffer {
  behind: number
  ahead: number
  diverged: boolean
}

interface SecretOffer {
  warnings: string[]
  scanFailed: boolean
  previewToken: string | null
}

export interface PullRequestCreateFormProps {
  ticketId: string
  checkoutId: string
  prepare: PullRequestPrepare
  onCreated: (snapshot: PullRequestSnapshot) => void
  onCancel?: () => void
  onPull?: () => void
  onSync?: () => void
  onUpdateFromBase?: () => void
  onOpenMerge?: () => void
}

function detectImageBytes(bytes: Uint8Array): string | null {
  if (
    bytes.length >= 8 &&
    bytes[0] === 0x89 &&
    bytes[1] === 0x50 &&
    bytes[2] === 0x4e &&
    bytes[3] === 0x47 &&
    bytes[4] === 0x0d &&
    bytes[5] === 0x0a &&
    bytes[6] === 0x1a &&
    bytes[7] === 0x0a
  ) {
    return 'image/png'
  }

  if (bytes.length >= 3 && bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff) {
    return 'image/jpeg'
  }

  if (
    bytes.length >= 6 &&
    bytes[0] === 0x47 &&
    bytes[1] === 0x49 &&
    bytes[2] === 0x46 &&
    bytes[3] === 0x38 &&
    (bytes[4] === 0x37 || bytes[4] === 0x39) &&
    bytes[5] === 0x61
  ) {
    return 'image/gif'
  }

  if (
    bytes.length >= 12 &&
    bytes[0] === 0x52 &&
    bytes[1] === 0x49 &&
    bytes[2] === 0x46 &&
    bytes[3] === 0x46 &&
    bytes[8] === 0x57 &&
    bytes[9] === 0x45 &&
    bytes[10] === 0x42 &&
    bytes[11] === 0x50
  ) {
    return 'image/webp'
  }

  return null
}

function bytesToBase64(bytes: Uint8Array): string {
  let binary = ''
  const chunk = 0x8000
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk))
  }

  return btoa(binary)
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) {
    return `${bytes} B`
  }

  if (bytes < 1024 * 1024) {
    return `${(bytes / 1024).toFixed(1)} KB`
  }

  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
}

function stepLabel(step: PullRequestStepId, provider: string): string {
  switch (step) {
    case 'commit':
      return 'Commit local changes'
    case 'track':
      return 'Check or publish remote branch'
    case 'sync':
      return 'Fetch and check sync'
    case 'push':
      return 'Push branch'
    case 'upload':
      return 'Upload images'
    case 'create':
      return provider === 'gitlab' ? 'Create merge request' : 'Create pull request'
  }
}

function stepMeta(status: PullRequestStepStatus): { label: string; tone: ChipTone; icon: typeof Clock; spin?: boolean } {
  switch (status) {
    case 'running':
      return { label: 'Running', tone: 'running', icon: Loader2, spin: true }
    case 'done':
      return { label: 'Done', tone: 'success', icon: CheckCircle2 }
    case 'skipped':
      return { label: 'Skipped', tone: 'neutral', icon: CheckCircle2 }
    case 'failed':
      return { label: 'Failed', tone: 'danger', icon: XCircle }
    default:
      return { label: 'Waiting', tone: 'neutral', icon: Clock }
  }
}

export function PullRequestCreateForm({
  ticketId,
  checkoutId,
  prepare,
  onCreated,
  onCancel,
  onPull,
  onSync,
  onUpdateFromBase,
  onOpenMerge,
}: PullRequestCreateFormProps) {
  const formId = useId()
  const fileInputRef = useRef<HTMLInputElement | null>(null)
  const imageSeqRef = useRef(0)

  const isGitLab = prepare.provider === 'gitlab'
  const actionLabel = isGitLab ? 'Create merge request' : 'Create pull request'

  const [commitMessage, setCommitMessage] = useState(prepare.defaultCommitMessage)
  const [title, setTitle] = useState(prepare.defaultTitle)
  const [targetBranch, setTargetBranch] = useState(prepare.targetBranch ?? prepare.targetBranches[0] ?? 'main')
  const [draft, setDraft] = useState(false)
  const [description, setDescription] = useState(prepare.defaultDescription)
  const [descTab, setDescTab] = useState<'write' | 'preview'>('write')
  const [images, setImages] = useState<AttachedImage[]>([])
  const [evidenceOpen, setEvidenceOpen] = useState(false)
  const [imageError, setImageError] = useState<string | null>(null)
  const [dragging, setDragging] = useState(false)

  const [steps, setSteps] = useState<StepView[] | null>(null)
  const [running, setRunning] = useState(false)
  const [failedStep, setFailedStep] = useState<PullRequestStepId | null>(null)
  const [uploadedImages, setUploadedImages] = useState<UploadedPrImage[]>([])
  const [recovery, setRecovery] = useState<RecoveryOffer | null>(null)
  const [secretOffer, setSecretOffer] = useState<SecretOffer | null>(null)
  const [secretsReviewed, setSecretsReviewed] = useState(false)
  const [formError, setFormError] = useState<string | null>(null)

  const addFiles = async (fileList: FileList | File[]) => {
    setImageError(null)
    const incoming = Array.from(fileList)
    if (incoming.length === 0) {
      return
    }

    if (images.length + incoming.length > MAX_IMAGES) {
      setImageError(`Attach at most ${MAX_IMAGES} images.`)
      return
    }

    const accepted: AttachedImage[] = []
    for (const file of incoming) {
      if (file.size === 0) {
        setImageError(`"${file.name}" is empty.`)
        return
      }

      if (file.size > MAX_IMAGE_BYTES) {
        setImageError(`"${file.name}" is larger than 10 MB.`)
        return
      }

      const buffer = await file.arrayBuffer()
      const bytes = new Uint8Array(buffer)
      const mime = detectImageBytes(bytes)
      if (!mime) {
        setImageError(`"${file.name}" is not a PNG, JPEG, GIF or WebP image.`)
        return
      }

      const dataBase64 = bytesToBase64(bytes)
      imageSeqRef.current += 1
      const stem = file.name.replace(/\.[^.]+$/, '') || `image-${imageSeqRef.current}`
      accepted.push({
        localId: `file-${imageSeqRef.current}`,
        fileName: file.name || `image-${imageSeqRef.current}.png`,
        alt: stem,
        sizeBytes: file.size,
        previewUrl: `data:${mime};base64,${dataBase64}`,
        dataBase64,
      })
    }

    setImages((prev) => [...prev, ...accepted])
    setUploadedImages([])
  }

  const addEvidence = (item: PullRequestEvidenceItem) => {
    setImageError(null)
    if (images.some((img) => img.evidenceId === item.id)) {
      return
    }

    if (images.length >= MAX_IMAGES) {
      setImageError(`Attach at most ${MAX_IMAGES} images.`)
      return
    }

    imageSeqRef.current += 1
    const sourceLabel = item.source === 'qa' ? `Browser QA #${item.runNumber}` : `Test run #${item.runNumber}`
    setImages((prev) => [
      ...prev,
      {
        localId: `evidence-${imageSeqRef.current}`,
        fileName: item.name,
        alt: item.name.replace(/\.[^.]+$/, '') || sourceLabel,
        sizeBytes: item.sizeBytes,
        previewUrl: item.previewUrl,
        evidenceId: item.id,
        sourceLabel,
      },
    ])
    setUploadedImages([])
  }

  const removeImage = (localId: string) => {
    setImages((prev) => prev.filter((img) => img.localId !== localId))
    setUploadedImages([])
    setImageError(null)
  }

  const updateAlt = (localId: string, alt: string) => {
    setImages((prev) => prev.map((img) => (img.localId === localId ? { ...img, alt } : img)))
    setUploadedImages([])
  }

  const handlePaste = (event: ClipboardEvent) => {
    const clipboardFiles: File[] = []
    for (const item of Array.from(event.clipboardData?.items ?? [])) {
      if (item.kind === 'file' && item.type.startsWith('image/')) {
        const file = item.getAsFile()
        if (file) {
          clipboardFiles.push(file)
        }
      }
    }

    if (clipboardFiles.length > 0) {
      event.preventDefault()
      void addFiles(clipboardFiles)
    }
  }

  const handleDrop = (event: DragEvent) => {
    event.preventDefault()
    setDragging(false)
    if (event.dataTransfer?.files?.length) {
      void addFiles(event.dataTransfer.files)
    }
  }

  const buildOrder = (): PullRequestStepId[] => {
    const order: PullRequestStepId[] = []
    if (prepare.hasChanges) {
      order.push('commit')
    }

    order.push('track', 'sync', 'push')
    if (images.length > 0) {
      order.push('upload')
    }

    order.push('create')
    return order
  }

  const executeFlow = async (resumeAt: PullRequestStepId | null) => {
    setFormError(null)
    setRecovery(null)

    if (!title.trim()) {
      setFormError('Enter a title before creating.')
      return
    }

    if (prepare.hasChanges && !resumeAt && !commitMessage.trim()) {
      setFormError('Enter a commit message for your uncommitted changes.')
      return
    }

    const order = buildOrder()
    const startIndex = resumeAt ? Math.max(0, order.indexOf(resumeAt)) : 0

    const initialSteps: StepView[] = order.map((id, idx) => {
      const existing = steps?.find((s) => s.id === id)
      if (idx < startIndex && existing) {
        return existing
      }

      return {
        id,
        label: stepLabel(id, prepare.provider),
        status: idx < startIndex ? 'done' : 'waiting',
      }
    })

    setSteps(initialSteps)
    setFailedStep(null)
    setRunning(true)

    let currentUploaded = startIndex <= order.indexOf('upload') ? [] : uploadedImages
    const imageInputs: PullRequestImageInput[] = images.map((img) => ({
      fileName: img.fileName,
      alt: img.alt,
      dataBase64: img.dataBase64 ?? null,
      evidenceId: img.evidenceId ?? null,
    }))

    try {
      for (let i = startIndex; i < order.length; i++) {
        const stepId = order[i]!
        setSteps((prev) =>
          prev ? prev.map((s) => (s.id === stepId ? { ...s, status: 'running', error: null, errorCode: null } : s)) : prev,
        )

        const payload: PullRequestFlowRequest = {
          checkoutId,
          commitMessage: commitMessage.trim(),
          title: title.trim(),
          description,
          targetBranch,
          draft,
          images: imageInputs,
          acknowledgeSecrets: secretOffer !== null && secretsReviewed,
          previewToken: secretOffer?.previewToken ?? null,
          uploadedImages: currentUploaded,
        }

        const result = await runPullRequestStep(ticketId, stepId, payload)

        setSteps((prev) =>
          prev
            ? prev.map((s) =>
                s.id === stepId
                  ? {
                      ...s,
                      status: result.status,
                      detail: result.detail,
                      error: result.error,
                      errorCode: result.errorCode,
                    }
                  : s,
              )
            : prev,
        )

        if (result.uploadedImages) {
          currentUploaded = result.uploadedImages
          setUploadedImages(result.uploadedImages)
        }

        if (result.status === 'failed') {
          setFailedStep(stepId)
          if (result.errorCode === 'branch_behind' || result.errorCode === 'branch_diverged') {
            setRecovery({ behind: result.behind, ahead: result.ahead, diverged: result.diverged })
          }

          if (result.errorCode === 'secrets_detected' || result.errorCode === 'secret_scan_failed') {
            setSecretOffer({
              warnings: result.secretWarnings ?? [],
              scanFailed: result.secretScanFailed,
              previewToken: result.previewToken ?? null,
            })
            setSecretsReviewed(false)
          }

          return
        }

        if (stepId === 'push' || stepId === 'track') {
          setSecretOffer(null)
          setSecretsReviewed(false)
        }

        if (stepId === 'create' && result.snapshot) {
          onCreated(result.snapshot)
          return
        }
      }
    } catch (err: unknown) {
      const message = apiErrorMessage(err, 'The pull request step failed.')
      const currentRunning = order[startIndex]!
      setFailedStep((prev) => prev ?? currentRunning)
      setSteps((prev) => {
        if (!prev) {
          return prev
        }

        const runningItem = prev.find((s) => s.status === 'running')
        const targetId = runningItem?.id ?? currentRunning
        setFailedStep(targetId)
        return prev.map((s) => (s.id === targetId ? { ...s, status: 'failed', error: message } : s))
      })
    } finally {
      setRunning(false)
    }
  }

  const remoteBlocked = Boolean(prepare.remoteError) || prepare.provider === 'unsupported'
  const cliBlocked = !remoteBlocked && !prepare.cliAvailable

  return (
    <form
      aria-label={actionLabel}
      onSubmit={(e) => {
        e.preventDefault()
        void executeFlow(null)
      }}
      onPaste={handlePaste}
      className="flex flex-col gap-4"
    >
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-border pb-2.5">
        <div className="min-w-0">
          <h3 className="flex items-center gap-2 text-title font-semibold text-foreground">
            <GitPullRequest aria-hidden="true" className="size-4 shrink-0 text-primary" />
            <span>{actionLabel}</span>
          </h3>
          {prepare.repository && (
            <p className="mt-0.5 break-all font-mono text-code text-muted-foreground">
              {prepare.repository} · {prepare.sourceBranch} → {targetBranch}
            </p>
          )}
        </div>
        {onCancel && (
          <Button variant="ghost" disabled={running} onClick={onCancel} className="h-8 px-2.5 text-meta">
            Cancel
          </Button>
        )}
      </div>

      {remoteBlocked && (
        <div role="alert" className="flex items-start gap-2 rounded-card border border-danger/40 bg-card p-3 text-ui text-foreground">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-danger" />
          <p className="min-w-0 break-words">{prepare.remoteError ?? 'Unsupported remote.'}</p>
        </div>
      )}

      {cliBlocked && (
        <div role="alert" className="flex items-start gap-2 rounded-card border border-warning/40 bg-card p-3 text-ui text-foreground">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          <p className="min-w-0 break-words">
            {isGitLab ? 'GitLab CLI (glab) was not found.' : 'GitHub CLI (gh) was not found.'}{' '}
            {prepare.cliHint && (
              <>
                Install it and sign in with <code className="font-mono text-code">{prepare.cliHint}</code>.
              </>
            )}
          </p>
        </div>
      )}

      {prepare.hasChanges && (
        <Field label="Commit message" id={`${formId}-commit`} hint="Uncommitted changes will be committed first.">
          {({ id }) => (
            <textarea
              id={id}
              rows={2}
              disabled={running}
              value={commitMessage}
              onChange={(e) => setCommitMessage(e.target.value)}
              placeholder="Describe the changes to commit"
              className={FIELD_INPUT_CLASS}
            />
          )}
        </Field>
      )}

      <div className="grid grid-cols-1 gap-3 @[560px]:grid-cols-[minmax(0,1fr)_180px]">
        <Field label="Title" id={`${formId}-title`}>
          {({ id }) => (
            <input
              id={id}
              type="text"
              maxLength={256}
              disabled={running}
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              className={FIELD_INPUT_CLASS}
            />
          )}
        </Field>

        <Field label="Target branch" id={`${formId}-target`}>
          {({ id }) => (
            <select
              id={id}
              disabled={running}
              value={targetBranch}
              onChange={(e) => setTargetBranch(e.target.value)}
              className={`${FIELD_INPUT_CLASS} font-mono text-code`}
            >
              {(prepare.targetBranches.length > 0 ? prepare.targetBranches : [targetBranch]).map((branch) => (
                <option key={branch} value={branch}>
                  {branch}
                </option>
              ))}
            </select>
          )}
        </Field>
      </div>

      <div className="flex flex-col gap-2">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <span className="text-meta font-semibold text-muted-foreground">Description</span>
          <Tabs
            label="Description mode"
            idPrefix={`${formId}-desc`}
            value={descTab}
            onChange={setDescTab}
            items={[
              { id: 'write', label: 'Write' },
              { id: 'preview', label: 'Preview' },
            ]}
          />
        </div>

        <TabPanel idPrefix={`${formId}-desc`} tabId="write" active={descTab === 'write'}>
          <label htmlFor={`${formId}-body`} className="sr-only">
            Description Markdown
          </label>
          <textarea
            id={`${formId}-body`}
            rows={8}
            disabled={running}
            value={description}
            onChange={(e) => setDescription(e.target.value)}
            placeholder="Describe the changes, testing and context (Markdown supported; paste images here)"
            className={`${FIELD_INPUT_CLASS} font-mono text-code`}
          />
        </TabPanel>

        <TabPanel idPrefix={`${formId}-desc`} tabId="preview" active={descTab === 'preview'}>
          <div className="min-h-40 rounded-card border border-border bg-card p-3 text-ui">
            {description.trim() ? (
              <Markdown text={description} />
            ) : (
              <p className="text-muted-foreground">Nothing to preview yet.</p>
            )}
          </div>
        </TabPanel>
      </div>

      <section aria-label="Images" className="flex flex-col gap-2.5">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <span className="text-meta font-semibold text-muted-foreground">
            Images ({images.length}/{MAX_IMAGES})
          </span>
          <div className="flex flex-wrap items-center gap-2">
            <input
              ref={fileInputRef}
              type="file"
              accept="image/png,image/jpeg,image/gif,image/webp"
              multiple
              disabled={running}
              onChange={(e) => {
                if (e.target.files) {
                  void addFiles(e.target.files)
                  e.target.value = ''
                }
              }}
              className="sr-only"
              aria-label="Choose image files"
            />
            <Button
              variant="secondary"
              disabled={running || images.length >= MAX_IMAGES}
              onClick={() => fileInputRef.current?.click()}
              className="h-8 px-2.5 text-meta"
            >
              <ImagePlus aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Add image</span>
            </Button>
            <Button
              variant="secondary"
              disabled={running || prepare.evidence.length === 0}
              aria-expanded={evidenceOpen}
              onClick={() => setEvidenceOpen((prev) => !prev)}
              className="h-8 px-2.5 text-meta"
            >
              <FolderKanban aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Add evidence{prepare.evidence.length > 0 ? ` (${prepare.evidence.length})` : ''}</span>
            </Button>
          </div>
        </div>

        <div
          onDragOver={(e) => {
            e.preventDefault()
            setDragging(true)
          }}
          onDragLeave={() => setDragging(false)}
          onDrop={handleDrop}
          className={`rounded-card border border-dashed px-3 py-3 text-center text-meta transition-colors duration-150 ${
            dragging ? 'border-primary bg-muted text-foreground' : 'border-border bg-surface/60 text-muted-foreground'
          }`}
        >
          Drop or paste PNG, JPEG, GIF or WebP images here (up to {MAX_IMAGES} files, 10 MB each).
        </div>

        {!isGitLab && prepare.repository && (
          <p className="flex items-start gap-1.5 text-meta text-muted-foreground">
            <Info aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-running" />
            <span>
              Images are uploaded to the branch kanbanshift-assets of {prepare.repository}. Everyone who can see the repository can see them.
            </span>
          </p>
        )}

        {imageError && (
          <p role="alert" className="flex items-center gap-1.5 text-meta text-danger">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>{imageError}</span>
          </p>
        )}

        {evidenceOpen && prepare.evidence.length > 0 && (
          <div className="rounded-card border border-border bg-card p-2.5">
            <p className="mb-2 text-meta font-semibold text-muted-foreground">Ticket evidence screenshots</p>
            <ul className="grid grid-cols-1 gap-2 @[440px]:grid-cols-2">
              {prepare.evidence.map((item) => {
                const attached = images.some((img) => img.evidenceId === item.id)
                const label = item.source === 'qa' ? `Browser QA #${item.runNumber}` : `Test run #${item.runNumber}`
                return (
                  <li key={item.id} className="flex items-center gap-2 rounded-control border border-border bg-surface/50 p-2">
                    <img
                      src={item.previewUrl}
                      alt={item.name}
                      className="size-10 shrink-0 rounded-control border border-border object-cover"
                    />
                    <div className="min-w-0 flex-1">
                      <p className="truncate text-meta font-medium text-foreground">{item.name}</p>
                      <p className="text-meta text-muted-foreground">
                        {label} · {formatBytes(item.sizeBytes)}
                      </p>
                    </div>
                    <Button
                      variant="secondary"
                      disabled={running || attached || images.length >= MAX_IMAGES}
                      onClick={() => addEvidence(item)}
                      className="h-7 shrink-0 px-2 text-meta"
                    >
                      {attached ? 'Added' : 'Attach'}
                    </Button>
                  </li>
                )
              })}
            </ul>
          </div>
        )}

        {images.length > 0 && (
          <ul aria-label="Attached images" className="flex flex-col gap-2">
            {images.map((img) => (
              <li key={img.localId} className="flex flex-wrap items-center gap-2.5 rounded-card border border-border bg-card p-2.5">
                <img
                  src={img.previewUrl}
                  alt={img.alt}
                  className="size-12 shrink-0 rounded-control border border-border object-cover"
                />
                <div className="flex min-w-0 flex-1 flex-col gap-1">
                  <div className="flex flex-wrap items-center gap-2 text-meta">
                    <span className="truncate font-medium text-foreground">{img.fileName}</span>
                    <span className="text-muted-foreground">{formatBytes(img.sizeBytes)}</span>
                    {img.sourceLabel && <Chip>{img.sourceLabel}</Chip>}
                  </div>
                  <label className="flex items-center gap-1.5 text-meta text-muted-foreground">
                    <span className="shrink-0">Alt text</span>
                    <input
                      type="text"
                      disabled={running}
                      aria-label={`Alt text for ${img.fileName}`}
                      value={img.alt}
                      onChange={(e) => updateAlt(img.localId, e.target.value)}
                      className="h-7 min-w-0 flex-1 rounded-control border border-input bg-background px-2 text-meta text-foreground"
                    />
                  </label>
                </div>
                <Button
                  variant="icon"
                  disabled={running}
                  aria-label={`Remove ${img.fileName}`}
                  title={`Remove ${img.fileName}`}
                  onClick={() => removeImage(img.localId)}
                  className="size-8 shrink-0"
                >
                  <Trash2 aria-hidden="true" className="size-4" />
                </Button>
              </li>
            ))}
          </ul>
        )}
      </section>

      <label className="inline-flex cursor-pointer items-center gap-2 text-ui text-foreground">
        <input
          type="checkbox"
          disabled={running}
          checked={draft}
          onChange={(e) => setDraft(e.target.checked)}
          className="size-4 accent-primary"
        />
        <span>{isGitLab ? 'Create as draft merge request' : 'Create as draft pull request'}</span>
      </label>

      {formError && (
        <p role="alert" className="flex items-center gap-1.5 text-ui text-danger">
          <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
          <span>{formError}</span>
        </p>
      )}

      {steps && (
        <section aria-label="Pull request steps" className="flex flex-col gap-2 rounded-card border border-border bg-card p-3">
          <h4 className="text-meta font-semibold text-muted-foreground">Progress</h4>
          <ol className="flex flex-col gap-2">
            {steps.map((step) => {
              const meta = stepMeta(step.status)
              return (
                <li key={step.id} className="flex flex-col gap-1">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <span className="text-ui font-medium text-foreground">{step.label}</span>
                    <Chip tone={meta.tone} icon={meta.icon} spin={meta.spin}>
                      {meta.label}
                    </Chip>
                  </div>
                  {step.detail && <p className="text-meta text-muted-foreground">{step.detail}</p>}
                  {step.error && (
                    <p role="alert" className="text-meta text-danger">
                      {step.error}
                    </p>
                  )}
                </li>
              )
            })}
          </ol>

          {recovery && (
            <div className="mt-1 flex flex-col gap-2 rounded-card border border-warning/40 bg-surface p-2.5 text-meta text-foreground">
              <p>
                {recovery.diverged
                  ? `Local and remote branches diverged (${recovery.ahead} ahead, ${recovery.behind} behind). Resolve the divergence using one of the options below, then retry.`
                  : `Your branch is ${recovery.behind} commit${recovery.behind === 1 ? '' : 's'} behind the remote. Pull or update first, then retry.`}
              </p>
              <div className="flex flex-wrap items-center gap-2">
                {onPull && !recovery.diverged && (
                  <Button variant="secondary" disabled={running} onClick={onPull} className="h-8 px-2.5 text-meta">
                    <ArrowDown aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>Pull</span>
                  </Button>
                )}
                {onSync && !recovery.diverged && (
                  <Button variant="secondary" disabled={running} onClick={onSync} className="h-8 px-2.5 text-meta">
                    <RefreshCw aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>Sync</span>
                  </Button>
                )}
                {onUpdateFromBase && (
                  <Button variant="secondary" disabled={running} onClick={onUpdateFromBase} className="h-8 px-2.5 text-meta">
                    <GitPullRequestArrow aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>Update from base</span>
                  </Button>
                )}
                {onOpenMerge && (
                  <Button variant="secondary" disabled={running} onClick={onOpenMerge} className="h-8 px-2.5 text-meta">
                    <GitMerge aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>Merge into…</span>
                  </Button>
                )}
              </div>
            </div>
          )}

          {secretOffer && (
            <div className="mt-1 flex flex-col gap-2 rounded-card border border-warning/40 bg-surface p-2.5 text-meta text-foreground">
              <p className="font-semibold">
                {secretOffer.scanFailed
                  ? 'Could not scan outgoing commits for secrets.'
                  : 'Possible secrets detected in outgoing commits:'}
              </p>
              {secretOffer.warnings.length > 0 && (
                <ul className="list-disc pl-5 font-mono text-code">
                  {secretOffer.warnings.map((warning) => (
                    <li key={warning}>{warning}</li>
                  ))}
                </ul>
              )}
              <label className="inline-flex cursor-pointer items-center gap-2">
                <input
                  type="checkbox"
                  checked={secretsReviewed}
                  onChange={(e) => setSecretsReviewed(e.target.checked)}
                  className="size-4 accent-primary"
                />
                <span>I checked these warnings and want to push</span>
              </label>
            </div>
          )}

          {failedStep && !running && (
            <div className="flex flex-wrap items-center gap-2 pt-1">
              <Button
                variant="primary"
                disabled={secretOffer !== null && !secretsReviewed}
                onClick={() => void executeFlow(failedStep)}
                className="h-8 px-3 text-meta"
              >
                <RotateCw aria-hidden="true" className="size-3.5 shrink-0" />
                <span>Retry</span>
              </Button>
            </div>
          )}
        </section>
      )}

      <div className="flex flex-wrap items-center justify-end gap-2 border-t border-border pt-3">
        {prepare.cliHint && (
          <span className="mr-auto text-meta text-muted-foreground">
            Uses <code className="font-mono text-code">{prepare.cliHint}</code>. Never force-pushes.
          </span>
        )}
        <Button
          type="submit"
          variant="primary"
          disabled={running || remoteBlocked || !title.trim()}
        >
          {running ? (
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          ) : (
            <GitPullRequest aria-hidden="true" className="size-4" />
          )}
          <span>{running ? 'Working…' : actionLabel}</span>
        </Button>
      </div>
    </form>
  )
}
