import type { ProviderKind } from '../features/providers/providerApi'

export type WorkflowStepKey = 'backlog' | 'explain' | 'plan' | 'implement' | 'testing' | 'codeReview' | 'done'
export type AgentWorkflowStepKey = 'explain' | 'plan' | 'implement' | 'testing' | 'codeReview'

export interface StepOption<T extends string = WorkflowStepKey> {
  readonly value: T
  readonly label: string
}

export interface ProviderLabelOption<T extends string = ProviderKind> {
  readonly value: T
  readonly label: string
}

export const WORKFLOW_STEP_OPTIONS: readonly StepOption<WorkflowStepKey>[] = [
  { value: 'backlog', label: 'Backlog' },
  { value: 'explain', label: 'Explain' },
  { value: 'plan', label: 'Plan' },
  { value: 'implement', label: 'Implement' },
  { value: 'testing', label: 'Testing' },
  { value: 'codeReview', label: 'Code Review' },
  { value: 'done', label: 'Done' },
]

/** Steps where workflow agents or verification checks actually run (excludes Backlog and Done). */
export const AGENT_WORKFLOW_STEP_OPTIONS: readonly StepOption<AgentWorkflowStepKey>[] = [
  { value: 'explain', label: 'Explain' },
  { value: 'plan', label: 'Plan' },
  { value: 'implement', label: 'Implement' },
  { value: 'testing', label: 'Testing' },
  { value: 'codeReview', label: 'Code Review' },
]

export const PROVIDER_OPTIONS: readonly ProviderLabelOption<ProviderKind>[] = [
  { value: 'claudeCode', label: 'Claude Code' },
  { value: 'codex', label: 'Codex' },
  { value: 'geminiCli', label: 'Gemini CLI' },
]

export const PROVIDER_SCOPE_OPTIONS: readonly ProviderLabelOption<'*' | ProviderKind>[] = [
  { value: '*', label: 'All providers' },
  ...PROVIDER_OPTIONS,
]

const STEP_META = new Map<string, { canonical: WorkflowStepKey; label: string; order: number }>()
for (let i = 0; i < WORKFLOW_STEP_OPTIONS.length; i += 1) {
  const item = WORKFLOW_STEP_OPTIONS[i]!
  const meta = { canonical: item.value, label: item.label, order: i }
  STEP_META.set(item.value, meta)
  STEP_META.set(item.value.toLowerCase(), meta)
}
const planMeta = STEP_META.get('plan')!
STEP_META.set('planReview', planMeta)
STEP_META.set('planreview', planMeta)

const PROVIDER_META = new Map<string, { canonical: ProviderKind; label: string; order: number }>([
  ['claudeCode', { canonical: 'claudeCode', label: 'Claude Code', order: 0 }],
  ['claudecode', { canonical: 'claudeCode', label: 'Claude Code', order: 0 }],
  ['claude', { canonical: 'claudeCode', label: 'Claude Code', order: 0 }],
  ['codex', { canonical: 'codex', label: 'Codex', order: 1 }],
  ['geminiCli', { canonical: 'geminiCli', label: 'Gemini CLI', order: 2 }],
  ['geminicli', { canonical: 'geminiCli', label: 'Gemini CLI', order: 2 }],
  ['gemini', { canonical: 'geminiCli', label: 'Gemini CLI', order: 2 }],
])

function extractScopeTokens(primary?: readonly string[] | string | null, fallback?: string | null): string[] {
  const source =
    Array.isArray(primary) && primary.length > 0
      ? primary
      : typeof primary === 'string' && primary.trim().length > 0
        ? primary.split(',')
        : typeof fallback === 'string' && fallback.trim().length > 0
          ? fallback.split(',')
          : []

  const tokens: string[] = []
  for (const item of source) {
    if (typeof item === 'string') {
      for (const piece of item.split(',')) {
        const trimmed = piece.trim()
        if (trimmed.length > 0) {
          tokens.push(trimmed)
        }
      }
    }
  }

  return tokens
}

/**
 * Formats one or more workflow step keys (`steps` array or comma-separated `step` string)
 * into canonical display names sorted in workflow order, or `"All steps"` for `*`.
 */
export function formatStepScope(steps?: readonly string[] | string | null, fallbackStep?: string | null): string {
  const tokens = extractScopeTokens(steps, fallbackStep)

  if (tokens.length === 0 || tokens.includes('*')) {
    return 'All steps'
  }

  const known: { canonical: string; label: string; order: number }[] = []
  const seenKnown = new Set<string>()
  const unknown: string[] = []
  const seenUnknown = new Set<string>()

  for (const token of tokens) {
    const meta = STEP_META.get(token) ?? STEP_META.get(token.toLowerCase())

    if (meta) {
      if (!seenKnown.has(meta.canonical)) {
        seenKnown.add(meta.canonical)
        known.push(meta)
      }
    } else if (!seenUnknown.has(token)) {
      seenUnknown.add(token)
      unknown.push(token)
    }
  }

  known.sort((a, b) => a.order - b.order)
  return [...known.map((item) => item.label), ...unknown].join(', ')
}

/**
 * Formats one or more provider keys (`providers` array or comma-separated `provider` string)
 * into canonical display names sorted in provider order, or `"All providers"` for `*`.
 */
export function formatProviderScope(providers?: readonly string[] | string | null, fallbackProvider?: string | null): string {
  const tokens = extractScopeTokens(providers, fallbackProvider)

  if (tokens.length === 0 || tokens.includes('*')) {
    return 'All providers'
  }

  const known: { canonical: string; label: string; order: number }[] = []
  const seenKnown = new Set<string>()
  const unknown: string[] = []
  const seenUnknown = new Set<string>()

  for (const token of tokens) {
    const meta = PROVIDER_META.get(token) ?? PROVIDER_META.get(token.toLowerCase())

    if (meta) {
      if (!seenKnown.has(meta.canonical)) {
        seenKnown.add(meta.canonical)
        known.push(meta)
      }
    } else if (!seenUnknown.has(token)) {
      seenUnknown.add(token)
      unknown.push(token)
    }
  }

  known.sort((a, b) => a.order - b.order)
  return [...known.map((item) => item.label), ...unknown].join(', ')
}

export function formatRuleKindLabel(kind: 'skill' | 'hook' | 'mcp'): string {
  if (kind === 'skill') {
    return 'skill'
  }

  if (kind === 'hook') {
    return 'hook'
  }

  return 'MCP read tool'
}

export const WORKFLOW_REASON_LABELS: Record<string, string> = {
  formalRunning: 'Checking rules',
  formalDecision: 'Formal verification',
}

export const WORKFLOW_ACTION_LABELS: Record<string, string> = {
  waiveFormal: 'Not applicable…',
}

export const AGENT_ROLE_LABELS: Record<string, string> = {
  lead: 'Lead',
  worker: 'Worker',
  reviewer: 'Reviewer',
  split: 'Split',
  clarify: 'Clarification',
  formal: 'Formal verification',
  browserQa: 'Browser QA',
}

export function formatAgentRole(role: string | null | undefined): string {
  if (!role) {
    return 'Agent'
  }

  return AGENT_ROLE_LABELS[role] ?? role
}
