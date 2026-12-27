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
  primary: 'brand-action bg-primary px-3 font-medium text-primary-foreground hover:opacity-90',
  secondary: 'border border-border bg-card px-3 font-medium text-foreground hover:bg-muted',
  ghost: 'px-2.5 font-medium text-muted-foreground hover:bg-muted hover:text-foreground',
  icon: 'w-8 p-0 text-muted-foreground hover:bg-muted hover:text-foreground',
}

/**
 * Shared button primitive (UI guidelines).
 * 32px tall; the `icon` variant requires `aria-label` and supplies a matching tooltip.
 */
export function Button({ variant = 'secondary', type = 'button', className, title, 'aria-label': ariaLabel, ...rest }: ButtonProps) {
  const resolvedTitle = variant === 'icon' ? (title ?? ariaLabel) : title
  const classes = [
    'inline-flex h-8 shrink-0 cursor-pointer items-center justify-center gap-1.5 rounded-control text-ui transition-[background-color,border-color,color,opacity] duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50',
    VARIANT_CLASSES[variant],
    className,
  ]
    .filter(Boolean)
    .join(' ')

  return <button {...rest} type={type} aria-label={ariaLabel} title={resolvedTitle} className={classes} />
}
