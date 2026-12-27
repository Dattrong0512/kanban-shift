import { Terminal } from 'lucide-react'
import { terminalProviderLabel } from '../agents/terminalApi'
import type { ProviderKind } from '../providers/providerApi'
import type { SlashCommand } from './chatApi'

export interface SlashCommandMenuProps {
  listboxId: string
  optionIdPrefix: string
  provider: ProviderKind
  commands: readonly SlashCommand[]
  activeIndex: number
  onHighlight: (index: number) => void
  onSelect: (command: SlashCommand) => void
}

function sourceBadgeLabel(command: SlashCommand): string | null {
  if (command.action === 'applySkill') return 'KanbanShift skill'
  if (command.source === 'skill') {
    return 'Skill'
  }

  if (command.source === 'project') {
    return 'Project'
  }

  if (command.source === 'user') {
    return 'User'
  }

  return null
}

/**
 * Accessible listbox of slash commands for the active provider, shown above the chat input
 * when the user types `/` at the start of a message.
 */
export function SlashCommandMenu({
  listboxId,
  optionIdPrefix,
  provider,
  commands,
  activeIndex,
  onHighlight,
  onSelect,
}: SlashCommandMenuProps) {
  if (commands.length === 0) {
    return null
  }

  return (
    <div
      data-testid="slash-command-menu"
      className="absolute right-0 bottom-full left-0 z-40 mb-2 overflow-hidden rounded-lg border border-border bg-card shadow-card-drag"
    >
      <div className="flex items-center justify-between gap-2 border-b border-border px-3 py-1.5 text-meta font-semibold text-muted-foreground">
        <span>{terminalProviderLabel(provider)} commands</span>
        <span className="font-normal">Enter or Tab to pick · Esc to close</span>
      </div>

      <div
        id={listboxId}
        role="listbox"
        aria-label={`${terminalProviderLabel(provider)} slash commands`}
        className="max-h-[248px] overflow-y-auto p-1"
      >
        {commands.map((command, index) => {
          const isActive = index === activeIndex
          const sourceLabel = sourceBadgeLabel(command)
          return (
            <div
              key={`${command.source}:${command.name}`}
              id={`${optionIdPrefix}-${index}`}
              role="option"
              aria-selected={isActive}
              onMouseEnter={() => onHighlight(index)}
              onMouseDown={(event) => {
                // Keep focus on the textarea so selecting never flickers focus away.
                event.preventDefault()
                onSelect(command)
              }}
              className={`flex cursor-pointer items-start justify-between gap-2 rounded-md px-2.5 py-1.5 text-left transition-colors duration-150 ${
                isActive ? 'bg-primary/15 text-foreground' : 'text-foreground hover:bg-muted/70'
              }`}
            >
              <div className="flex min-w-0 flex-1 flex-col gap-0.5">
                <div className="flex min-w-0 flex-wrap items-baseline gap-1.5">
                  <span className="font-mono text-code font-medium text-foreground">/{command.name}</span>
                  {command.argumentHint && (
                    <span className="truncate font-mono text-meta text-muted-foreground">{command.argumentHint}</span>
                  )}
                </div>
                {command.description && (
                  <span className="line-clamp-1 text-meta text-muted-foreground">{command.description}</span>
                )}
              </div>

              <div className="flex shrink-0 items-center gap-1 pt-0.5">
                {sourceLabel && (
                  <span className="inline-flex items-center rounded-pill bg-surface px-1.5 py-0.5 text-meta text-muted-foreground">
                    {sourceLabel}
                  </span>
                )}
                {command.action === 'terminal' && (
                  <span className="inline-flex items-center gap-1 rounded-pill border border-border bg-surface px-1.5 py-0.5 text-meta text-muted-foreground">
                    <Terminal aria-hidden="true" className="size-3 shrink-0" />
                    <span>In terminal</span>
                  </span>
                )}
              </div>
            </div>
          )
        })}
      </div>
    </div>
  )
}
