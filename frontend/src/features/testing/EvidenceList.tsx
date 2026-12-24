import { useState } from 'react'
import { Download, FileText, ImageOff, Trash2 } from 'lucide-react'
import type { TestEvidence } from '../workflow/workflowApi'
import { formatSize } from './testFormat'
import { evidenceUrl } from './testReportApi'

interface ItemProps {
  ticketId: string
  item: TestEvidence
}

const isPicture = (item: TestEvidence) => item.kind === 'screenshot' && item.contentType.startsWith('image/')

/** Before and After first and side by side, then other pictures. */
function pictureRank(item: TestEvidence): number {
  return item.label.startsWith('Before') ? 0 : item.label.startsWith('After') ? 1 : 2
}

/** The files a test left. A deleted file keeps its place and says so. */
export function EvidenceList({ ticketId, evidence }: { ticketId: string; evidence: TestEvidence[] }) {
  if (evidence.length === 0) {
    return <p className="text-ui text-muted-foreground">No evidence for this test.</p>
  }

  const pictures = evidence.filter(isPicture).sort((a, b) => pictureRank(a) - pictureRank(b))
  const videos = evidence.filter((e) => e.kind === 'video')
  const files = evidence.filter((e) => !isPicture(e) && e.kind !== 'video')
  const hasTrace = files.some((e) => e.kind === 'trace' && e.deletedAt === null)

  return (
    <div className="flex flex-col gap-3">
      {pictures.length > 0 && (
        <ul aria-label="Screenshots" className="grid gap-3 @[520px]:grid-cols-2">
          {pictures.map((item) => (
            <li key={item.id}>
              <Picture ticketId={ticketId} item={item} />
            </li>
          ))}
        </ul>
      )}
      {videos.map((item) => (
        <Video key={item.id} ticketId={ticketId} item={item} />
      ))}
      {files.length > 0 && (
        <ul aria-label="Files" className="flex flex-col gap-1">
          {files.map((item) => (
            <li key={item.id}>
              <FileLink ticketId={ticketId} item={item} />
            </li>
          ))}
        </ul>
      )}
      {hasTrace && (
        <p className="text-meta text-muted-foreground">
          Console and network messages are in the trace. Open it with <code className="font-mono">npx playwright show-trace</code>. A trace can hold
          passwords and tokens.
        </p>
      )}
    </div>
  )
}

function Deleted({ label }: { label: string }) {
  return (
    <p className="flex items-center gap-1.5 rounded-card border border-dashed border-border px-3 py-2 text-ui text-muted-foreground">
      <Trash2 aria-hidden="true" className="size-4 shrink-0" />
      {label}: Evidence deleted
    </p>
  )
}

function Picture({ ticketId, item }: ItemProps) {
  const [failed, setFailed] = useState(false)

  if (item.deletedAt !== null) {
    return <Deleted label={item.label} />
  }

  if (failed) {
    return (
      <p className="flex items-center gap-1.5 text-ui text-muted-foreground">
        <ImageOff aria-hidden="true" className="size-4 shrink-0" />
        {item.label}: the picture could not be loaded.
      </p>
    )
  }

  const url = evidenceUrl(ticketId, item.id)
  return (
    <figure className="flex flex-col gap-1">
      <figcaption className="text-meta text-muted-foreground">{item.label}</figcaption>
      <a href={url} target="_blank" rel="noreferrer" title="Open in full size" className="block overflow-hidden rounded-card border border-border bg-surface">
        <img src={url} alt={item.label} loading="lazy" onError={() => setFailed(true)} className="max-h-64 w-full object-contain" />
      </a>
    </figure>
  )
}

function Video({ ticketId, item }: ItemProps) {
  if (item.deletedAt !== null) {
    return <Deleted label={item.label} />
  }

  return (
    <figure className="flex flex-col gap-1">
      <figcaption className="text-meta text-muted-foreground">
        {item.label} · {formatSize(item.sizeBytes)}
      </figcaption>
      <video controls preload="metadata" aria-label={item.label} src={evidenceUrl(ticketId, item.id)} className="max-h-80 w-full rounded-card border border-border bg-surface" />
    </figure>
  )
}

function FileLink({ ticketId, item }: ItemProps) {
  if (item.deletedAt !== null) {
    return <Deleted label={item.label} />
  }

  const isText = item.contentType === 'text/plain'
  const Icon = isText ? FileText : Download
  return (
    <a
      href={evidenceUrl(ticketId, item.id, !isText)}
      {...(isText ? { target: '_blank', rel: 'noreferrer' } : { download: true })}
      className="inline-flex items-center gap-1.5 text-ui text-link hover:underline"
    >
      <Icon aria-hidden="true" className="size-4 shrink-0" />
      {item.label} <span className="text-meta text-muted-foreground">({formatSize(item.sizeBytes)})</span>
    </a>
  )
}
