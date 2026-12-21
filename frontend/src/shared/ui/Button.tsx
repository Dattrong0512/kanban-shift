import type { ButtonHTMLAttributes, Ref } from 'react'

export type ButtonVariant = 'primary' | 'secondary' | 'ghost' | 'icon'

type CommonButtonProps = Omit<ButtonHTMLAttributes<HTMLButtonElement>, 'aria-label'> & {
  ref?: Ref<HTMLButtonElement>
}

export type ButtonProps =
  | (CommonButtonProps & {
      variant?: Exclude<ButtonVariant, 'icon'>
      'aria-label'?: string
    })
  | (CommonButtonProps & {
      variant: 'icon'
      'aria-label': string
    })

const VARIANT_CLASSES: Record<ButtonVariant, string> = {
  primary: 'bg-primary px-4 font-medium text-primary-foreground shadow-[0_1px_2px_rgb(26_25_24/0.08)] hover:opacity-92',
  secondary: 'border border-border bg-card px-4 font-medium text-foreground shadow-card hover:border-input/60 hover:bg-muted/70',
  ghost: 'px-3 font-medium text-muted-foreground hover:bg-muted hover:text-foreground',
  icon: 'w-9 p-0 text-muted-foreground hover:bg-muted hover:text-foreground',
}

/**
 * Shared Warm Paper button primitive (UI guidelines).
 * Always 36px tall and pill-shaped; the `icon` variant requires `aria-label` and supplies a matching tooltip.
 */
export function Button({ variant = 'secondary', type = 'button', className, title, 'aria-label': ariaLabel, ...rest }: ButtonProps) {
  const resolvedTitle = variant === 'icon' ? (title ?? ariaLabel) : title
  const classes = [
    'inline-flex h-9 shrink-0 cursor-pointer items-center justify-center gap-2 rounded-pill text-[14px] transition-[background-color,border-color,color,opacity] duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50',
    VARIANT_CLASSES[variant],
    className,
  ]
    .filter(Boolean)
    .join(' ')

  return <button {...rest} type={type} aria-label={ariaLabel} title={resolvedTitle} className={classes} />
}
