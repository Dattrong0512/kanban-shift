import { useRef, type KeyboardEvent } from 'react'

export interface SegmentedOption<T extends string> {
  value: T
  label: string
}

interface Props<T extends string> {
  label: string
  options: readonly SegmentedOption<T>[]
  value: T
  disabled?: boolean
  onChange: (next: T) => void
  className?: string
}

/** Keyboard-accessible pill segmented control (radiogroup with arrow-key navigation). */
export function SegmentedToggle<T extends string>({
  label,
  options,
  value,
  disabled = false,
  onChange,
  className,
}: Props<T>) {
  const buttonRefs = useRef<(HTMLButtonElement | null)[]>([])

  const onKeyDown = (event: KeyboardEvent<HTMLButtonElement>, index: number) => {
    if (disabled || options.length <= 1) {
      return
    }

    let nextIndex = -1

    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') {
      nextIndex = (index + 1) % options.length
    } else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') {
      nextIndex = (index - 1 + options.length) % options.length
    } else if (event.key === 'Home') {
      nextIndex = 0
    } else if (event.key === 'End') {
      nextIndex = options.length - 1
    }

    if (nextIndex >= 0) {
      event.preventDefault()
      const next = options[nextIndex]

      if (next) {
        onChange(next.value)
        buttonRefs.current[nextIndex]?.focus()
      }
    }
  }

  return (
    <div
      role="radiogroup"
      aria-label={label}
      className={['inline-flex flex-wrap items-center gap-1', className].filter(Boolean).join(' ')}
    >
      {options.map((option, index) => {
        const selected = option.value === value
        return (
          <button
            key={option.value}
            ref={(el) => {
              buttonRefs.current[index] = el
            }}
            type="button"
            role="radio"
            aria-checked={selected}
            tabIndex={selected ? 0 : -1}
            disabled={disabled}
            onClick={() => onChange(option.value)}
            onKeyDown={(event) => onKeyDown(event, index)}
            className={`h-8 cursor-pointer rounded-control px-3 text-meta transition-colors duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50 ${
              selected
                ? 'bg-muted font-semibold text-foreground'
                : 'font-medium text-muted-foreground hover:bg-muted/60 hover:text-foreground'
            }`}
          >
            {option.label}
          </button>
        )
      })}
    </div>
  )
}
