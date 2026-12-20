import { Radio } from 'lucide-react'

export interface BroadcastToggleButtonProps {
  enabled: boolean
  groupedCount: number
  onToggle: () => void
  className?: string
}

const DEFAULT_TOOLTIP = 'Broadcast input: what you type goes to every underlined tab (Ctrl+click tabs to choose)'

/**
 * Dock tab-bar toggle button for terminal-native broadcast input (matching mockup `.iconbtn[aria-pressed="true"]`).
 */
export function BroadcastToggleButton({ enabled, groupedCount, onToggle, className }: BroadcastToggleButtonProps) {
  const label = groupedCount > 0 ? `Broadcast input (${groupedCount} tabs grouped)` : 'Broadcast input'
  const pressedStyle = enabled
    ? 'bg-[color-mix(in_oklab,var(--primary)_14%,var(--muted))] text-primary'
    : 'text-muted-foreground hover:bg-muted hover:text-foreground'

  return (
    <button
      type="button"
      data-broadcast=""
      aria-pressed={enabled}
      aria-label={label}
      title={DEFAULT_TOOLTIP}
      onClick={onToggle}
      className={[
        'inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-lg border-0 transition-colors duration-150 ease-out',
        pressedStyle,
        className,
      ]
        .filter(Boolean)
        .join(' ')}
    >
      <Radio aria-hidden="true" className="size-4" />
    </button>
  )
}
