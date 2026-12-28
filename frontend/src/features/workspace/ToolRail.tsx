import { ClipboardList, FileText, FlaskConical, Folder, GitCompareArrows, MessageSquare, Terminal, Users } from 'lucide-react'
import type { WorkspaceTab } from './workspaceTabs'

interface Props {
  current: string | null
  files: boolean
  chat: boolean
  changes: number
  terminals: number
  onTab: (tab: WorkspaceTab) => void
  onFiles: () => void
  onTeam: () => void
  onChat: () => void
}

export function ToolRail({ current, files, chat, changes, terminals, onTab, onFiles, onTeam, onChat }: Props) {
  const tools = [
    { icon: MessageSquare, label: 'Chat', active: chat, run: onChat },
    { icon: FileText, label: 'Ticket', active: current === 'ticket', run: () => onTab('ticket') },
    { icon: ClipboardList, label: 'Plan', active: current === 'plan', run: () => onTab('plan') },
    { icon: Folder, label: 'Files and Git', active: files, run: onFiles },
    { icon: GitCompareArrows, label: 'Changes', active: current === 'changes', run: () => onTab('changes'), count: changes },
    { icon: Terminal, label: 'Terminal', active: current === 'terminal', run: () => onTab('terminal'), count: terminals },
    { icon: FlaskConical, label: 'Tests and evidence', active: current === 'test', run: () => onTab('test') },
    { icon: Users, label: 'Agent team', run: onTeam },
  ]
  return (
    <nav aria-label="Workspace tools" className="flex w-10 shrink-0 flex-col items-center gap-1 overflow-y-auto border-l border-border/60 bg-surface py-2">
      {tools.map(({ icon: Icon, label, active, run, count }) => (
        <button
          key={label}
          type="button"
          aria-label={`Show or hide ${label}`}
          aria-pressed={active}
          title={count ? `${label} (${count})` : label}
          onClick={run}
          className="relative grid size-8 shrink-0 cursor-pointer place-items-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground aria-pressed:bg-muted aria-pressed:text-brand-text"
        >
          <Icon aria-hidden className="size-4" />
          {!!count && <span aria-hidden className="absolute right-1 bottom-1 size-1.5 rounded-pill bg-primary" />}
        </button>
      ))}
    </nav>
  )
}
