import {
  AlertTriangle,
  CirclePause,
  Copy,
  FolderGit2,
  GitBranch,
  Globe,
  Layers,
  PencilLine,
  ShieldCheck,
  Trash2,
} from 'lucide-react'
import { Button, Chip } from '../../../components'
import {
  formatProviderScope,
  formatStepScope,
  type AutomationEntry,
  type GlobalRuleProjectRef,
} from './automationApi'

export interface AgentItemRowProps {
  entry: AutomationEntry
  overridesGlobalName: string | null
  usedBy?: readonly GlobalRuleProjectRef[]
  overriddenBy?: readonly GlobalRuleProjectRef[]
  readOnlyNotice?: string
  busy: boolean
  onTrust?: () => void
  onDisable?: () => void
  onEdit?: () => void
  onCopy?: () => void
  onPromote?: () => void
  onDelete?: () => void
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
    return `Step: ${formatStepScope(rule.steps, rule.step)} · Provider: ${formatProviderScope(rule.providers, rule.provider)}`
  }

  if (rule.kind === 'hook') {
    const mode = rule.blocking ? 'Blocking' : 'Non-blocking'
    const workingDir = rule.repoRoot ? 'Repository root' : 'Ticket workspace'
    return `Event: ${rule.event} · Step: ${formatStepScope(rule.steps, rule.step)} · ${mode} · ${workingDir} · ${rule.timeout}s · order ${rule.order}`
  }

  return 'Project read-only MCP tool'
}

/**
 * Shared Warm Paper item row for Skills, Hooks, and Project MCP read tools.
 * Shows name, scope chip, trust/enabled state chip, version, override indicator, applies-to metadata, and actions.
 */
export function AgentItemRow({
  entry,
  overridesGlobalName,
  usedBy,
  overriddenBy,
  readOnlyNotice,
  busy,
  onTrust,
  onDisable,
  onEdit,
  onCopy,
  onPromote,
  onDelete,
}: AgentItemRowProps) {
  const scope = scopeBadge(entry)
  const status = statusBadge(entry)
  const canEdit = entry.rule.sourceHash === null && Boolean(onEdit)
  const isActive = entry.enabled && entry.trusted
  const usageCount = usedBy?.length ?? 0
  const usageLabel = `Used by ${usageCount} ${usageCount === 1 ? 'project' : 'projects'}`
  const usedByNames = usedBy && usedBy.length > 0 ? usedBy.map((project) => project.projectName).join(', ') : ''
  const overriddenByNames = overriddenBy && overriddenBy.length > 0 ? overriddenBy.map((project) => project.projectName).join(', ') : ''
  const hasUsageRow = usedBy !== undefined || overriddenByNames.length > 0
  const hasActions = Boolean((isActive ? onDisable : onTrust) || canEdit || onCopy || onPromote || onDelete)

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

      {hasUsageRow && (
        <div className="flex flex-wrap items-center gap-2">
          {usedBy !== undefined && (
            <Chip
              tone="neutral"
              icon={FolderGit2}
              title={usedByNames ? `Active in: ${usedByNames}` : 'Not active in any project'}
            >
              {usageLabel}
            </Chip>
          )}
          {usedByNames.length > 0 && <span className="text-[13px] text-muted-foreground">{usedByNames}</span>}
          {overriddenByNames.length > 0 && (
            <Chip tone="warning" icon={Layers}>
              {`Overridden in ${overriddenByNames}`}
            </Chip>
          )}
        </div>
      )}

      <p className="text-[13px] text-muted-foreground">{appliesToSummary(entry)}</p>

      {readOnlyNotice && <p className="text-[13px] text-muted-foreground">{readOnlyNotice}</p>}

      {entry.rule.sourceHash && (
        <p className="break-all font-mono text-[12px] text-muted-foreground">Repository SHA-256 {entry.rule.sourceHash}</p>
      )}

      <pre className="max-h-40 overflow-auto whitespace-pre-wrap break-words rounded-input bg-muted p-2.5 font-mono text-[12.5px] text-foreground">
        {entry.rule.body}
      </pre>

      {hasActions && (
        <div className="flex flex-wrap items-center gap-2">
          {isActive && onDisable && (
            <Button variant="secondary" disabled={busy} onClick={onDisable}>
              <CirclePause aria-hidden="true" className="size-4" />
              Disable
            </Button>
          )}
          {!isActive && onTrust && (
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
          {onCopy && (
            <Button variant="secondary" disabled={busy} onClick={onCopy}>
              <Copy aria-hidden="true" className="size-4" />
              Copy to projects…
            </Button>
          )}
          {onPromote && (
            <Button variant="secondary" disabled={busy} onClick={onPromote}>
              <Globe aria-hidden="true" className="size-4" />
              Promote to global
            </Button>
          )}
          {onDelete && (
            <Button variant="secondary" disabled={busy} onClick={onDelete} className="hover:text-danger">
              <Trash2 aria-hidden="true" className="size-4" />
              Delete
            </Button>
          )}
        </div>
      )}
    </article>
  )
}
