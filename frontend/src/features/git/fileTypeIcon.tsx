import { FileText } from 'lucide-react'

export interface FileTypeBadgeInfo {
  label: string
  toneClass: string
}

const BADGE_BY_EXTENSION: Record<string, FileTypeBadgeInfo> = {
  ts: { label: 'TS', toneClass: 'border-primary/25 bg-primary/10 text-primary' },
  mts: { label: 'TS', toneClass: 'border-primary/25 bg-primary/10 text-primary' },
  cts: { label: 'TS', toneClass: 'border-primary/25 bg-primary/10 text-primary' },
  tsx: { label: 'TSX', toneClass: 'border-primary/30 bg-primary/12 text-primary' },
  js: { label: 'JS', toneClass: 'border-warning/30 bg-warning/10 text-warning' },
  mjs: { label: 'JS', toneClass: 'border-warning/30 bg-warning/10 text-warning' },
  cjs: { label: 'JS', toneClass: 'border-warning/30 bg-warning/10 text-warning' },
  jsx: { label: 'JS', toneClass: 'border-warning/30 bg-warning/10 text-warning' },
  cs: { label: 'CS', toneClass: 'border-success/30 bg-success/10 text-success' },
  csx: { label: 'CS', toneClass: 'border-success/30 bg-success/10 text-success' },
  csproj: { label: 'CS', toneClass: 'border-success/30 bg-success/10 text-success' },
  slnx: { label: 'CS', toneClass: 'border-success/30 bg-success/10 text-success' },
  json: { label: 'JSON', toneClass: 'border-warning/25 bg-warning/10 text-warning' },
  jsonc: { label: 'JSON', toneClass: 'border-warning/25 bg-warning/10 text-warning' },
  css: { label: 'CSS', toneClass: 'border-running/30 bg-running/10 text-running' },
  scss: { label: 'CSS', toneClass: 'border-running/30 bg-running/10 text-running' },
  less: { label: 'CSS', toneClass: 'border-running/30 bg-running/10 text-running' },
  md: { label: 'MD', toneClass: 'border-border bg-muted text-muted-foreground' },
  mdx: { label: 'MD', toneClass: 'border-border bg-muted text-muted-foreground' },
  sql: { label: 'SQL', toneClass: 'border-running/30 bg-running/10 text-running' },
  sh: { label: 'SH', toneClass: 'border-success/25 bg-success/10 text-success' },
  bash: { label: 'SH', toneClass: 'border-success/25 bg-success/10 text-success' },
  zsh: { label: 'SH', toneClass: 'border-success/25 bg-success/10 text-success' },
  ps1: { label: 'PS1', toneClass: 'border-running/30 bg-running/10 text-running' },
  psm1: { label: 'PS1', toneClass: 'border-running/30 bg-running/10 text-running' },
  psd1: { label: 'PS1', toneClass: 'border-running/30 bg-running/10 text-running' },
  yml: { label: 'YML', toneClass: 'border-danger/25 bg-danger/10 text-danger' },
  yaml: { label: 'YML', toneClass: 'border-danger/25 bg-danger/10 text-danger' },
  html: { label: 'HTML', toneClass: 'border-danger/25 bg-danger/10 text-danger' },
  htm: { label: 'HTML', toneClass: 'border-danger/25 bg-danger/10 text-danger' },
  xml: { label: 'XML', toneClass: 'border-border bg-muted text-muted-foreground' },
  svg: { label: 'SVG', toneClass: 'border-running/25 bg-running/10 text-running' },
}

/** Resolves a concise monochrome/tinted language badge for a file path, or `null` for generic files. */
export function getFileTypeBadge(path: string): FileTypeBadgeInfo | null {
  const normalized = path.replace(/\\/g, '/').replace(/\/+$/, '')
  const baseName = (normalized.split('/').at(-1) ?? '').toLowerCase()

  if (!baseName) {
    return null
  }

  const dot = baseName.lastIndexOf('.')

  if (dot < 0 || dot === baseName.length - 1) {
    return null
  }

  const ext = baseName.slice(dot + 1)
  return BADGE_BY_EXTENSION[ext] ?? null
}

export interface FileTypeIconProps {
  path: string
  className?: string
}

/** Compact CSP-safe language badge (no external icon pack, no inline styles). */
export function FileTypeIcon({ path, className }: FileTypeIconProps) {
  const badge = getFileTypeBadge(path)

  if (!badge) {
    return (
      <span
        aria-hidden="true"
        className={`inline-flex h-[18px] w-[26px] shrink-0 items-center justify-center rounded-[4px] border border-border bg-muted text-muted-foreground ${className ?? ''}`}
      >
        <FileText className="size-3" />
      </span>
    )
  }

  return (
    <span
      aria-hidden="true"
      data-file-badge={badge.label}
      className={`inline-flex h-[18px] min-w-[26px] shrink-0 items-center justify-center rounded-[4px] border px-1 font-mono text-[12px] font-semibold leading-none tracking-tight ${badge.toneClass} ${className ?? ''}`}
    >
      {badge.label}
    </span>
  )
}
