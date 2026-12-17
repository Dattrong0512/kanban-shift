import {
  AlertTriangle,
  CirclePause,
  FolderGit2,
  GitBranch,
  Globe,
  Layers,
  PencilLine,
  ShieldCheck,
  Trash2,
} from 'lucide-react'
import { Button, Chip } from '../../../components'
import { formatSkillProvider, formatWorkflowStep, type AutomationEntry } from './automationApi'

export interface AgentItemRowProps {
  entry: AutomationEntry
  overridesGlobalName: string | null
  busy: boolean
  onTrust: () => void
  onDisable: () => void
  onEdit?: () => void
  onDelete: () => void
}

function scopeBadge(entry: AutomationEntry) {
  if (entry.rule.global) {
    return { label: 'Global', icon: Globe, tone: 'primary' as const }
  }

  if (entry.rule.sourceHash !== null) {
    return { label: 'Repository', icon: GitBranch, tone: 'neutral' as const }
  }

  return { label: 'Project', icon: FolderGit2, tone: 'neutral' as const }
}

function statusBadge(entry: AutomationEntry) {
  if (entry.enabled && entry.trusted) {
    return { label: 'Enabled', icon: ShieldCheck, tone: 'success' as const }
  }

  if (!entry.enabled && entry.trusted) {
    return { label: 'Disabled', icon: CirclePause, tone: 'neutral' as const }
  }

  return { label: 'Needs review', icon: AlertTriangle, tone: 'warning' as const }
}

function appliesToSummary(entry: AutomationEntry): string {
  const { rule } = entry

  if (rule.kind === 'skill') {
    return `Step: ${formatWorkflowStep(rule.step)} · Provider: ${formatSkillProvider(rule.provider)}`
  }

  if (rule.kind === 'hook') {
    const mode = rule.blocking ? 'Blocking' : 'Non-blocking'
    const workingDir = rule.repoRoot ? 'Repository root' : 'Ticket workspace'
    return `Event: ${rule.event} · Step: ${formatWorkflowStep(rule.step)} · ${mode} · ${workingDir} · ${rule.timeout}s · order ${rule.order}`
  }

  return 'Project read-only MCP tool'
}

/**
 * Shared Warm Paper item row for Skills, Hooks, and Project MCP read tools.
 * Shows name, scope chip, trust/enabled state chip, version, override indicator, applies-to metadata, and actions.
 */
export function AgentItemRow({ entry, overridesGlobalName, busy, onTrust, onDisable, onEdit, onDelete }: AgentItemRowProps) {
  const scope = scopeBadge(entry)
  const status = statusBadge(entry)
  const canEdit = entry.rule.sourceHash === null && Boolean(onEdit)
  const isActive = entry.enabled && entry.trusted

  return (
    <article
      aria-label={`${entry.rule.name} (${scope.label})`}
      className="flex flex-col gap-2.5 rounded-card border border-border bg-surface p-3.5 text-[13px]"
    >
      <div className="flex flex-wrap items-center gap-2">
        <span className="text-[14px] font-semibold text-foreground">{entry.rule.name}</span>
        <Chip tone={scope.tone} icon={scope.icon}>
          {scope.label}
        </Chip>
        <Chip tone={status.tone} icon={status.icon}>
          {status.label}
        </Chip>
        <span className="font-mono text-[12.5px] text-muted-foreground">v{entry.version}</span>
        {overridesGlobalName && (
          <Chip tone="warning" icon={Layers}>
            overrides Global {overridesGlobalName}
          </Chip>
        )}
      </div>

      <p className="text-[13px] text-muted-foreground">{appliesToSummary(entry)}</p>

      {entry.rule.sourceHash && (
        <p className="break-all font-mono text-[12px] text-muted-foreground">Repository SHA-256 {entry.rule.sourceHash}</p>
      )}

      <pre className="max-h-40 overflow-auto whitespace-pre-wrap break-words rounded-input bg-muted p-2.5 font-mono text-[12.5px] text-foreground">
        {entry.rule.body}
      </pre>

      <div className="flex flex-wrap items-center gap-2">
        {isActive ? (
          <Button variant="secondary" disabled={busy} onClick={onDisable}>
            <CirclePause aria-hidden="true" className="size-4" />
            Disable
          </Button>
        ) : (
          <Button variant="secondary" disabled={busy} onClick={onTrust}>
            <ShieldCheck aria-hidden="true" className="size-4 text-success" />
            Trust and enable
          </Button>
        )}
        {canEdit && onEdit && (
          <Button variant="secondary" disabled={busy} onClick={onEdit}>
            <PencilLine aria-hidden="true" className="size-4" />
            Edit
          </Button>
        )}
        <Button variant="secondary" disabled={busy} onClick={onDelete} className="hover:text-danger">
          <Trash2 aria-hidden="true" className="size-4" />
          Delete
        </Button>
      </div>
    </article>
  )
}
