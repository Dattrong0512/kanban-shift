import { ArrowRight, BookMarked, BookOpen, CheckCircle2, Layers, ShieldCheck, Webhook } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle } from '../../../components'
import type { AgentOverviewTabProps, AgentTabId } from './types'

const QUICK_LINKS: readonly { id: Exclude<AgentTabId, 'overview'>; label: string; summary: string; icon: typeof BookMarked }[] = [
  { id: 'skills', label: 'Skills', summary: 'Project and global SKILL.md guidance injected by step and provider.', icon: BookMarked },
  { id: 'hooks', label: 'Hooks', summary: 'Provider-agnostic lifecycle commands and repository hook suggestions.', icon: Webhook },
  { id: 'tools', label: 'Tools & permissions', summary: 'Per-project approval defaults, read-only MCP tools, and permission rules.', icon: ShieldCheck },
  { id: 'verification', label: 'Verification', summary: 'Approved test and build commands run before code review.', icon: CheckCircle2 },
  { id: 'memory', label: 'Memory', summary: 'Verified project conventions and search settings.', icon: BookOpen },
]

/**
 * Mount slot for the AI agent Overview tab.
 * Renders a clean Warm Paper placeholder until P1-C drops in `<AgentOverviewTab projectId={projectId} onSelectTab={onSelectTab} />`.
 */
export function AgentOverviewSlot({ projectId, projectName, onSelectTab }: AgentOverviewTabProps) {
  return (
    <Card as="section" aria-label="Overview" data-project-id={projectId} padding="none" className="max-w-[840px]">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Overview</CardTitle>
          <p className="text-[13px] text-muted-foreground">
            Effective AI agent configuration preview{projectName ? ` for ${projectName}` : ' for this project'}.
          </p>
        </div>
      </CardHeader>

      <div className="flex flex-col gap-4 p-4">
        <div className="flex items-start gap-3 rounded-card border border-border bg-surface p-4">
          <Layers aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
          <div className="flex flex-col gap-1">
            <h3 className="text-[14px] font-semibold text-foreground">Effective configuration preview</h3>
            <p className="text-[13px] text-muted-foreground">
              The live effective-config preview for active skills, hooks, approval defaults, read-only MCP tools, verification commands, and verified memory
              is rendered here. Use the sections below to edit each area now.
            </p>
          </div>
        </div>

        <ul aria-label="AI agent configuration sections" className="grid gap-2.5 sm:grid-cols-2">
          {QUICK_LINKS.map(({ id, label, summary, icon: Icon }) => (
            <li key={id} className="flex flex-col justify-between gap-3 rounded-card border border-border bg-surface p-3.5">
              <div className="flex flex-col gap-1">
                <span className="inline-flex items-center gap-2 text-[14px] font-semibold text-foreground">
                  <Icon aria-hidden="true" className="size-4 text-muted-foreground" />
                  <span>{label}</span>
                </span>
                <p className="text-[13px] text-muted-foreground">{summary}</p>
              </div>
              <div>
                <Button variant="secondary" onClick={() => onSelectTab(id)}>
                  <span>Open {label}</span>
                  <ArrowRight aria-hidden="true" className="size-4" />
                </Button>
              </div>
            </li>
          ))}
        </ul>
      </div>
    </Card>
  )
}
