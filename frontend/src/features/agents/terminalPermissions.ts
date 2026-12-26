import type { ApprovalMode } from './approvals'
import type { TerminalPermissionMode } from './terminalApi'

export type TerminalProvider = 'claudeCode' | 'codex'

export interface PermissionOption {
  value: TerminalPermissionMode
  label: string
  hint: string
}

const CLAUDE_PERMISSION_MODES: readonly PermissionOption[] = [
  { value: 'default', label: 'Default', hint: 'Claude prompts before file edits and shell commands.' },
  { value: 'acceptEdits', label: 'Accept edits', hint: 'Auto-accepts file edits; prompts before shell commands.' },
  { value: 'bypassPermissions', label: 'Bypass permissions', hint: 'Runs tools without permission prompts.' },
]

const CODEX_PERMISSION_MODES: readonly PermissionOption[] = [
  { value: 'default', label: 'Default', hint: 'Codex uses its standard approval and sandbox prompts.' },
  { value: 'fullAccess', label: 'Full access', hint: 'Bypasses Codex approvals and sandbox.' },
]

/** The CLI permission mode of a terminal that matches a ticket's approval level (D15). */
export function terminalPermissionFor(provider: TerminalProvider, level: ApprovalMode): TerminalPermissionMode {
  if (level === 'fullAccess') {
    return provider === 'codex' ? 'fullAccess' : 'bypassPermissions'
  }

  return level === 'autoEdits' && provider === 'claudeCode' ? 'acceptEdits' : 'default'
}

export function permissionModesForProvider(provider: TerminalProvider): readonly PermissionOption[] {
  return provider === 'codex' ? CODEX_PERMISSION_MODES : CLAUDE_PERMISSION_MODES
}
