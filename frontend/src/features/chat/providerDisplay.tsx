import { Code2, Gem, Sparkles } from 'lucide-react'
import { formatShortModel } from '../agents/agentApi'
import { terminalProviderLabel } from '../agents/terminalApi'
import { effortLabel, filterVisibleModels } from '../providers/ModelEffortPicker'
import type { ProviderKind, ProviderStatus } from '../providers/providerApi'
import type { AgentChoice } from '../workflow/workflowApi'

export function ProviderIcon({ provider, className }: { provider: ProviderKind; className?: string }) {
  if (provider === 'codex') {
    return <Code2 aria-hidden="true" className={className} />
  }

  if (provider === 'geminiCli') {
    return <Gem aria-hidden="true" className={className} />
  }

  return <Sparkles aria-hidden="true" className={className} />
}

/** Short human label for one model id using the provider catalog when available. */
export function resolveShortModelLabel(
  provider: ProviderKind,
  model: string | null | undefined,
  providers: readonly ProviderStatus[] = [],
): string {
  const trimmed = model?.trim() ?? ''
  const status = providers.find((item) => item.kind === provider)
  const visible = filterVisibleModels(status?.models ?? [])

  if (trimmed) {
    const exact = visible.find((m) => m.id === trimmed || m.id.toLowerCase() === trimmed.toLowerCase())

    if (exact) {
      return formatShortModel(exact.displayName) ?? exact.displayName
    }

    return formatShortModel(trimmed) ?? trimmed
  }

  const fallback = visible.find((m) => m.isDefault) ?? visible[0]

  if (fallback) {
    return formatShortModel(fallback.displayName) ?? fallback.displayName
  }

  return terminalProviderLabel(provider)
}

/** Concise label for a pending next model badge: e.g. "Opus 5.6 · High" or "Codex · gpt-5.4 · High". */
export function formatPendingAgentLabel(
  next: AgentChoice,
  currentProvider: ProviderKind,
  providers: readonly ProviderStatus[] = [],
): string {
  const parts: string[] = []
  const modelLabel = next.model?.trim()
    ? resolveShortModelLabel(next.provider, next.model, providers)
    : null

  if (next.provider !== currentProvider || !modelLabel) {
    parts.push(terminalProviderLabel(next.provider))
  }

  if (modelLabel && modelLabel !== terminalProviderLabel(next.provider)) {
    parts.push(modelLabel)
  }

  if (next.effort?.trim()) {
    parts.push(effortLabel(next.effort.trim()))
  }

  return parts.join(' · ')
}

/** Full Lead change line label: e.g. "Codex · gpt-5.4 · High". */
export function formatLeadChoiceLabel(
  choice: AgentChoice,
  providers: readonly ProviderStatus[] = [],
): string {
  const parts: string[] = [terminalProviderLabel(choice.provider)]

  if (choice.model?.trim()) {
    const short = resolveShortModelLabel(choice.provider, choice.model, providers)

    if (short && short !== parts[0]) {
      parts.push(short)
    }
  }

  if (choice.effort?.trim()) {
    parts.push(effortLabel(choice.effort.trim()))
  }

  return parts.join(' · ')
}
