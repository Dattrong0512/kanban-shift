import type { TicketCard } from '../jira/jiraApi'
import type { WorkflowCard } from '../workflow/workflowApi'

const PHRASE: Partial<Record<WorkflowCard['substate'], string>> = {
  awaitingUser: 'needs you',
  blocked: 'is blocked',
  interrupted: 'was interrupted',
}

/** UI guidelines: one sentence for the screen-reader status region when a card starts needing attention or reaches Done; null otherwise. */
export function announcement(prev: Map<string, WorkflowCard>, next: Map<string, WorkflowCard>, tickets: TicketCard[]): string | null {
  if (prev.size === 0) {
    return null // First load: nothing changed for the user.
  }

  const lines: string[] = []
  for (const [id, card] of next) {
    const before = prev.get(id)
    if (before && before.substate === card.substate && before.column === card.column) {
      continue
    }

    const key = tickets.find((t) => t.id === id)?.issueKey ?? 'A ticket'
    if (card.column === 'done' && before?.column !== 'done') {
      lines.push(`${key} is done`)
    } else if (PHRASE[card.substate] && before?.substate !== card.substate) {
      lines.push(`${key} ${PHRASE[card.substate]}`)
    }
  }

  return lines.length > 0 ? `${lines.join('. ')}.` : null
}
