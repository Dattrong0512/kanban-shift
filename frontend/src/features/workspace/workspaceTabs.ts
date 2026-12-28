import { normalizeColumn, type Column } from '../workflow/workflowApi'

export type WorkspaceTab = 'plan' | 'changes' | 'test' | 'terminal' | 'ticket' | 'logs'

/** What the user looks at in each step: the ticket before a plan exists, then the plan, then the code. */
export function defaultTabFor(step: Column | string | null): WorkspaceTab {
  const normalized = step ? normalizeColumn(step) : null

  switch (normalized) {
    case 'plan':
      return 'plan'
    case 'testing':
      return 'test'
    case 'implement':
    case 'codeReview':
    case 'done':
      return 'changes'
    default:
      return 'ticket'
  }
}
