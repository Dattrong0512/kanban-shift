import type { ReactNode } from 'react'
import {
  AlertTriangle,
  ArrowRight,
  BookMarked,
  BookOpen,
  CheckCircle2,
  CirclePause,
  FolderGit2,
  GitBranch,
  Globe,
  Layers,
  Lock,
  ShieldAlert,
  ShieldCheck,
  ShieldX,
  Webhook,
  Wrench,
} from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip } from '../../../components'
import { APPROVAL_MODES } from '../../../lib/approvals'
import type { ProviderKind } from '../../../lib/providers'
import {
  formatProviderLabel,
  formatWorkflowStepLabel,
  type AgentConfigPreviewHook,
  type AgentConfigPreviewMcpTools,
  type AgentConfigPreviewMemory,
  type AgentConfigPreviewPermissions,
  type AgentConfigPreviewSkills,
  type AgentMcpToolDescriptor,
  type WorkflowStepId,
} from './OverviewPreviewApi'
import type { AgentTabId } from './types'

function scopeBadge(
  item: { scope: string; sourceHash?: string | null; repoRoot?: boolean },
  isRepositoryRule: boolean,
) {
  const normalized = item.scope.toLowerCase()

  if (normalized === 'global') {
    return { label: 'Global', icon: Globe, tone: 'primary' as const }
  }

  if (
    isRepositoryRule ||
    normalized === 'repository' ||
    (item.sourceHash !== undefined && item.sourceHash !== null) ||
    item.repoRoot === true
  ) {
    return { label: 'Repository', icon: GitBranch, tone: 'neutral' as const }
  }

  return { label: 'Project', icon: FolderGit2, tone: 'neutral' as const }
}

function hookStatusBadge(hook: AgentConfigPreviewHook) {
  if (hook.active || (hook.enabled && hook.trusted)) {
    return { label: 'Active', icon: ShieldCheck, tone: 'success' as const }
  }

  if (!hook.enabled && hook.trusted) {
    return { label: 'Disabled', icon: CirclePause, tone: 'neutral' as const }
  }

  return { label: 'Needs review', icon: AlertTriangle, tone: 'warning' as const }
}

export function SkillCatalogSection({
  skills,
  repositoryRuleIds,
  onSelectTab,
}: {
  skills: AgentConfigPreviewSkills
  repositoryRuleIds?: ReadonlySet<string>
  onSelectTab: (tab: AgentTabId) => void
}) {
  const usedChars = Math.max(0, skills.usedChars)
  const budgetChars = Math.max(0, skills.budgetChars)
  const ratio = budgetChars > 0 ? usedChars / budgetChars : 0
  const percent = Math.min(100, Math.round(ratio * 100))
  const hasOmitted = skills.omittedCount > 0
  const isOverBudget = hasOmitted || (budgetChars > 0 && usedChars > budgetChars)
  const isNearLimit = !isOverBudget && budgetChars > 0 && ratio > 0.85

  const meterBorderClass = isOverBudget ? 'border-danger' : isNearLimit ? 'border-warning' : 'border-border'
  const barFillClass = isOverBudget ? 'bg-danger' : isNearLimit ? 'bg-warning' : 'bg-primary'

  return (
    <Card as="section" aria-label="Skill catalog" padding="none">
      <CardHeader className="flex-wrap">
        <div className="flex flex-wrap items-center gap-2">
          <BookMarked aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <CardTitle as="h3">Skill catalog</CardTitle>
          <span className="text-[13px] text-muted-foreground">
            {skills.entries.length} of {skills.totalMatchingCount} matching
          </span>
        </div>
        <Button variant="secondary" onClick={() => onSelectTab('skills')}>
          <span>Manage skills</span>
          <ArrowRight aria-hidden="true" className="size-4" />
        </Button>
      </CardHeader>

      <div className="flex flex-col gap-3.5 p-4">
        <div className={`flex flex-col gap-2 rounded-card border bg-surface p-3.5 ${meterBorderClass}`}>
          <div className="flex flex-wrap items-center justify-between gap-2">
            <span className="text-[13px] font-semibold text-muted-foreground">Step brief character budget</span>
            <div className="flex flex-wrap items-center gap-2">
              <span className="font-mono text-[12.5px] tabular-nums text-foreground">
                {usedChars} / {budgetChars} chars
              </span>
              {isOverBudget && (
                <Chip tone="danger" icon={AlertTriangle}>
                  Over budget
                </Chip>
              )}
              {isNearLimit && (
                <Chip tone="warning" icon={AlertTriangle}>
                  Near limit
                </Chip>
              )}
              {hasOmitted && (
                <Chip tone="warning" icon={AlertTriangle}>
                  {skills.omittedCount} omitted
                </Chip>
              )}
            </div>
          </div>

          <div
            role="progressbar"
            aria-label="Skill catalog budget"
            aria-valuemin={0}
            aria-valuenow={usedChars}
            aria-valuemax={budgetChars}
            className="h-2 w-full overflow-hidden rounded-pill bg-muted"
          >
            <div className={`h-full rounded-pill transition-[width] duration-150 ease-out ${barFillClass}`} style={{ width: `${percent}%` }} />
          </div>

          {hasOmitted && (
            <p className="text-[13px] text-warning">
              {skills.omittedCount} matching {skills.omittedCount === 1 ? 'skill was' : 'skills were'} omitted from the step brief to stay within the{' '}
              {budgetChars}-character catalog budget. Shorten skill descriptions or narrow step/provider filters in Skills.
            </p>
          )}
        </div>

        {skills.entries.length === 0 ? (
          <p className="text-[14px] text-muted-foreground">No active skills match this step and provider.</p>
        ) : (
          <ul aria-label="Active skills in catalog" className="flex flex-col gap-2">
            {skills.entries.map((entry) => {
              const scope = scopeBadge(entry, Boolean(repositoryRuleIds?.has(entry.id)))

              return (
                <li key={`${entry.id}-${entry.version}`} className="flex flex-col gap-1 rounded-card border border-border bg-surface p-3">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="text-[14px] font-semibold text-foreground">{entry.name}</span>
                    <span className="font-mono text-[12.5px] text-muted-foreground">v{entry.version}</span>
                    <Chip tone={scope.tone} icon={scope.icon}>
                      {scope.label}
                    </Chip>
                    {entry.overridesGlobal && (
                      <Chip tone="warning" icon={Layers}>
                        overrides Global
                      </Chip>
                    )}
                  </div>
                  <p className="truncate text-[13px] text-muted-foreground" title={entry.description}>
                    {entry.description}
                  </p>
                </li>
              )
            })}
          </ul>
        )}
      </div>
    </Card>
  )
}

export function HooksSection({
  hooks,
  repositoryRuleIds,
  onSelectTab,
}: {
  hooks: readonly AgentConfigPreviewHook[]
  repositoryRuleIds?: ReadonlySet<string>
  onSelectTab: (tab: AgentTabId) => void
}) {
  const activeCount = hooks.filter((hook) => hook.active || (hook.enabled && hook.trusted)).length

  return (
    <Card as="section" aria-label="Hooks" padding="none">
      <CardHeader className="flex-wrap">
        <div className="flex flex-wrap items-center gap-2">
          <Webhook aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <CardTitle as="h3">Hooks</CardTitle>
          <span className="text-[13px] text-muted-foreground">
            {activeCount} active of {hooks.length} matching
          </span>
        </div>
        <Button variant="secondary" onClick={() => onSelectTab('hooks')}>
          <span>Manage hooks</span>
          <ArrowRight aria-hidden="true" className="size-4" />
        </Button>
      </CardHeader>

      <div className="flex flex-col gap-2.5 p-4">
        {hooks.length === 0 ? (
          <p className="text-[14px] text-muted-foreground">No hooks apply to this step.</p>
        ) : (
          <ul aria-label="Hooks for this step" className="flex flex-col gap-2">
            {hooks.map((hook) => {
              const scope = scopeBadge(hook, Boolean(repositoryRuleIds?.has(hook.id)))
              const status = hookStatusBadge(hook)

              return (
                <li key={hook.id} className="flex flex-col gap-1.5 rounded-card border border-border bg-surface p-3">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="text-[14px] font-semibold text-foreground">{hook.name}</span>
                    <Chip tone={scope.tone} icon={scope.icon}>
                      {scope.label}
                    </Chip>
                    <Chip tone={status.tone} icon={status.icon}>
                      {status.label}
                    </Chip>
                    {hook.blocking && (
                      <Chip tone="warning" icon={ShieldAlert}>
                        Blocking
                      </Chip>
                    )}
                    {hook.overridesGlobal && (
                      <Chip tone="warning" icon={Layers}>
                        overrides Global
                      </Chip>
                    )}
                  </div>
                  <p className="text-[13px] text-muted-foreground">
                    Event: <span className="font-mono text-[12.5px] text-foreground">{hook.event}</span> · Step:{' '}
                    <span>{formatWorkflowStepLabel(hook.step, hook.steps)}</span>
                  </p>
                </li>
              )
            })}
          </ul>
        )}
      </div>
    </Card>
  )
}

export function PermissionsSection({
  permissions,
  provider,
  onSelectTab,
}: {
  permissions: AgentConfigPreviewPermissions
  provider: ProviderKind
  onSelectTab: (tab: AgentTabId) => void
}) {
  const effectiveMeta = APPROVAL_MODES[permissions.effectiveApprovalMode] ?? APPROVAL_MODES.ask
  const defaultMeta = APPROVAL_MODES[permissions.projectDefaultApprovalMode] ?? APPROVAL_MODES.ask
  const providerLabel = formatProviderLabel(provider)

  return (
    <Card as="section" aria-label="Permissions & approval" padding="none">
      <CardHeader className="flex-wrap">
        <div className="flex flex-wrap items-center gap-2">
          <ShieldCheck aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <CardTitle as="h3">Permissions &amp; approval</CardTitle>
        </div>
        <Button variant="secondary" onClick={() => onSelectTab('tools')}>
          <span>Manage tools &amp; permissions</span>
          <ArrowRight aria-hidden="true" className="size-4" />
        </Button>
      </CardHeader>

      <div className="@container flex flex-col gap-3.5 p-4">
        <div className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3.5">
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-[13px] font-semibold text-muted-foreground">Effective approval mode</span>
            <Chip tone={effectiveMeta.tone} icon={effectiveMeta.icon}>
              {effectiveMeta.label}
            </Chip>
            {permissions.readOnlyStep && (
              <Chip tone="neutral" icon={Lock}>
                Read-only step
              </Chip>
            )}
          </div>
          <p className="text-[13px] text-muted-foreground">
            Project default for {providerLabel}: <span className="font-medium text-foreground">{defaultMeta.label}</span>.{' '}
            {permissions.readOnlyStep
              ? 'This step always enforces Read only regardless of the project default.'
              : effectiveMeta.help}
          </p>
        </div>

        <div className="grid gap-3 @[480px]:grid-cols-2">
          <section aria-label="Built-in always denied" className="min-w-0 break-words rounded-card border border-border bg-surface p-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 className="flex items-center gap-1.5 text-[13px] font-semibold text-danger">
                <ShieldX aria-hidden="true" className="size-4 shrink-0" />
                <span>Always denied</span>
              </h4>
              <span className="font-mono text-[12.5px] text-muted-foreground">{permissions.builtIn.alwaysDenied.length} built-in</span>
            </div>
            {permissions.builtIn.alwaysDenied.length > 0 && (
              <ul className="mt-1.5 ml-5 list-disc text-[13px] text-muted-foreground">
                {permissions.builtIn.alwaysDenied.map((item) => (
                  <li key={item}>{item}</li>
                ))}
              </ul>
            )}
          </section>

          <section aria-label="Built-in allowed without asking" className="min-w-0 break-words rounded-card border border-border bg-surface p-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h4 className="flex items-center gap-1.5 text-[13px] font-semibold text-success">
                <ShieldCheck aria-hidden="true" className="size-4 shrink-0" />
                <span>Allowed without asking</span>
              </h4>
              <span className="font-mono text-[12.5px] text-muted-foreground">{permissions.builtIn.alwaysAllowed.length} built-in</span>
            </div>
            {permissions.builtIn.alwaysAllowed.length > 0 && (
              <ul className="mt-1.5 ml-5 list-disc text-[13px] text-muted-foreground">
                {permissions.builtIn.alwaysAllowed.map((item) => (
                  <li key={item}>{item}</li>
                ))}
              </ul>
            )}
          </section>
        </div>

        <div className="flex flex-col gap-2">
          <div className="flex flex-wrap items-baseline justify-between gap-2">
            <h4 className="text-[13px] font-semibold text-muted-foreground">
              Project custom rules ({permissions.projectRules.length})
            </h4>
            <span className="text-[13px] text-muted-foreground">Ticket-only rules are excluded from this preview.</span>
          </div>

          {permissions.projectRules.length === 0 ? (
            <p className="text-[13px] text-muted-foreground">No project custom rules configured.</p>
          ) : (
            <ul aria-label="Project custom permission rules" className="flex flex-col gap-1.5">
              {permissions.projectRules.map((rule) => (
                <li key={rule.id} className="flex flex-wrap items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[13px]">
                  {rule.decision === 'allow' ? (
                    <Chip tone="success" icon={ShieldCheck}>
                      Allow
                    </Chip>
                  ) : (
                    <Chip tone="danger" icon={ShieldX}>
                      Deny
                    </Chip>
                  )}
                  <span className="text-muted-foreground">{rule.kind === 'command' ? 'command' : 'tool'}</span>
                  <code className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-foreground" title={rule.pattern}>
                    {rule.pattern}
                  </code>
                </li>
              ))}
            </ul>
          )}
        </div>
      </div>
    </Card>
  )
}

function McpToolGroup({
  title,
  tools,
  emptyText,
  statusChip,
}: {
  title: string
  tools: readonly AgentMcpToolDescriptor[]
  emptyText: string
  statusChip?: ReactNode
}) {
  return (
    <section aria-label={title} className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <h4 className="text-[13px] font-semibold text-muted-foreground">{title}</h4>
          <span className="font-mono text-[12.5px] text-muted-foreground">{tools.length}</span>
        </div>
        {statusChip}
      </div>

      {tools.length === 0 ? (
        <p className="text-[13px] text-muted-foreground">{emptyText}</p>
      ) : (
        <ul className="flex flex-col gap-1.5">
          {tools.map((tool) => (
            <li key={tool.name} className="flex flex-col gap-0.5 text-[13px]">
              <code className="font-mono text-[12.5px] font-medium text-foreground">{tool.name}</code>
              {tool.description && <span className="text-muted-foreground">{tool.description}</span>}
            </li>
          ))}
        </ul>
      )}
    </section>
  )
}

export function McpToolsSection({
  mcpTools,
  onSelectTab,
}: {
  mcpTools: AgentConfigPreviewMcpTools
  onSelectTab: (tab: AgentTabId) => void
}) {
  const availableJiraTools = mcpTools.jiraConnected ? mcpTools.jira : []
  const totalCount = mcpTools.kanbanshift.length + availableJiraTools.length + mcpTools.project.length

  return (
    <Card as="section" aria-label="MCP tools" padding="none">
      <CardHeader className="flex-wrap">
        <div className="flex flex-wrap items-center gap-2">
          <Wrench aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <CardTitle as="h3">MCP tools</CardTitle>
          <span className="text-[13px] text-muted-foreground">
            {totalCount} {totalCount === 1 ? 'read-only tool' : 'read-only tools'}
          </span>
        </div>
        <Button variant="secondary" onClick={() => onSelectTab('tools')}>
          <span>Manage MCP tools</span>
          <ArrowRight aria-hidden="true" className="size-4" />
        </Button>
      </CardHeader>

      <div className="flex flex-col gap-3 p-4">
        <McpToolGroup
          title="KanbanShift tools"
          tools={mcpTools.kanbanshift}
          emptyText="No KanbanShift MCP tools granted for this step."
        />

        <McpToolGroup
          title="Jira tools"
          tools={availableJiraTools}
          emptyText={
            mcpTools.jiraConnected
              ? 'No allowlisted Jira read tools available.'
              : 'Jira is unavailable because Atlassian is not connected. Connect Jira in Settings to enable read-only Jira tools.'
          }
          statusChip={
            mcpTools.jiraConnected ? (
              <Chip tone="success" icon={CheckCircle2}>
                Connected
              </Chip>
            ) : (
              <Chip tone="warning" icon={AlertTriangle}>
                Unavailable
              </Chip>
            )
          }
        />

        <McpToolGroup
          title="Project read tools"
          tools={mcpTools.project}
          emptyText="No trusted project read tools enabled."
        />
      </div>
    </Card>
  )
}

export function MemorySection({
  memory,
  onSelectTab,
}: {
  memory: AgentConfigPreviewMemory
  onSelectTab: (tab: AgentTabId) => void
}) {
  const noteLabel = memory.verifiedCount === 1 ? 'verified note' : 'verified notes'

  return (
    <Card as="section" aria-label="Memory" padding="none">
      <CardHeader className="flex-wrap">
        <div className="flex flex-wrap items-center gap-2">
          <BookOpen aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <CardTitle as="h3">Memory</CardTitle>
        </div>
        <Button variant="secondary" onClick={() => onSelectTab('memory')}>
          <span>Manage memory</span>
          <ArrowRight aria-hidden="true" className="size-4" />
        </Button>
      </CardHeader>

      <div className="flex flex-col gap-2 p-4">
        <div className="flex flex-wrap items-center gap-2.5">
          <span className="text-[14px] font-semibold text-foreground">
            {memory.verifiedCount} {noteLabel}
          </span>
          {memory.wouldInject ? (
            <Chip tone="success" icon={CheckCircle2}>
              Injected in this step
            </Chip>
          ) : memory.verifiedCount === 0 ? (
            <Chip tone="neutral" icon={CirclePause}>
              No verified notes
            </Chip>
          ) : (
            <Chip tone="neutral" icon={CirclePause}>
              Not injected
            </Chip>
          )}
        </div>
        <p className="text-[13px] text-muted-foreground">
          {memory.wouldInject
            ? 'Verified project notes are eligible for injection into this step brief. Note contents are only shown in Memory.'
            : memory.verifiedCount === 0
              ? 'Verify project conventions in Memory to inject them into agent workflow steps.'
              : 'This workflow step does not inject project memory into an agent brief.'}
        </p>
      </div>
    </Card>
  )
}

export function VerificationSection({
  step,
  onSelectTab,
}: {
  step: WorkflowStepId
  onSelectTab: (tab: AgentTabId) => void
}) {
  return (
    <Card as="section" aria-label="Verification" padding="none">
      <CardHeader className="flex-wrap">
        <div className="flex flex-wrap items-center gap-2">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <CardTitle as="h3">Verification</CardTitle>
          {step === 'testing' && (
            <Chip tone="primary" icon={CheckCircle2}>
              Runs in Testing
            </Chip>
          )}
        </div>
        <Button variant="secondary" onClick={() => onSelectTab('verification')}>
          <span>Manage verification</span>
          <ArrowRight aria-hidden="true" className="size-4" />
        </Button>
      </CardHeader>

      <div className="p-4">
        <p className="text-[13px] text-muted-foreground">
          {step === 'testing'
            ? 'The Testing step executes approved project verification commands directly in the ticket workspace before Final Code Review.'
            : 'Approved project verification commands run during Testing and are auto-allowed without prompting in write steps.'}
        </p>
      </div>
    </Card>
  )
}
