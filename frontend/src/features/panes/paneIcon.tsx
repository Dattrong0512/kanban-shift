import { FileText, FlaskConical, GitCompare, GitPullRequest, Logs, MessageSquare, Terminal, Ticket, type LucideIcon } from 'lucide-react'
import { FileTypeIcon } from '../git/fileTypeIcon'
import type { PaneTab } from './paneTree'

const ICONS: Record<Exclude<PaneTab['kind'], 'file' | 'diff'>, LucideIcon> = {
  chat: MessageSquare,
  plan: FileText,
  changes: GitCompare,
  test: FlaskConical,
  ticket: Ticket,
  terminal: Terminal,
  logs: Logs,
  pullRequest: GitPullRequest,
}

/** The same icons as on the board. */
export function paneIcon(tab: PaneTab) {
  if (tab.kind === 'file' || tab.kind === 'diff') {
    return <FileTypeIcon path={tab.path} />
  }

  const Icon = ICONS[tab.kind]
  return <Icon aria-hidden="true" className="size-3.5 shrink-0" />
}
