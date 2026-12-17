import { cloneElement, isValidElement, useId, type ReactElement, type ReactNode } from 'react'
import { InlineCodeText } from './InlineCodeText'

export interface FieldControlProps {
  id: string
  'aria-invalid'?: true
  'aria-describedby'?: string
}

export interface FieldProps {
  id?: string
  label: string
  hint?: string
  error?: string | null
  required?: boolean
  className?: string
  children: ReactNode | ((controlProps: FieldControlProps) => ReactNode)
}

/** Shared input styling for Warm Paper controls (10px radius, 3:1 `--input` border). */
export const FIELD_INPUT_CLASS =
  'h-9 w-full rounded-input border border-input bg-card px-3 text-[14px] text-foreground placeholder:text-muted-foreground transition-colors duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50'

type ControlElementProps = {
  id?: string
  'aria-invalid'?: boolean | 'true' | 'false'
  'aria-describedby'?: string
}

/**
 * Shared form field with an always-visible label and inline error directly underneath (UI guidelines).
 */
export function Field({ id, label, hint, error, required = false, className, children }: FieldProps) {
  const generatedId = useId()
  const fieldId = id ?? generatedId
  const hintId = `${fieldId}-hint`
  const errorId = `${fieldId}-error`

  const describedByParts: string[] = []

  if (hint) {
    describedByParts.push(hintId)
  }

  if (error) {
    describedByParts.push(errorId)
  }

  const describedBy = describedByParts.length > 0 ? describedByParts.join(' ') : undefined
  const controlProps: FieldControlProps = {
    id: fieldId,
    ...(error ? { 'aria-invalid': true as const } : {}),
    ...(describedBy ? { 'aria-describedby': describedBy } : {}),
  }

  let content: ReactNode

  if (typeof children === 'function') {
    content = children(controlProps)
  } else if (isValidElement<ControlElementProps>(children)) {
    const existingDescribedBy = children.props['aria-describedby']
    const mergedDescribedBy = [existingDescribedBy, describedBy].filter(Boolean).join(' ') || undefined

    content = cloneElement(children as ReactElement<ControlElementProps>, {
      id: children.props.id ?? fieldId,
      ...(error ? { 'aria-invalid': true } : {}),
      ...(mergedDescribedBy ? { 'aria-describedby': mergedDescribedBy } : {}),
    })
  } else {
    content = children
  }

  const resolvedHtmlFor =
    typeof children !== 'function' && isValidElement<ControlElementProps>(children) && children.props.id ? children.props.id : fieldId

  const containerClass = ['flex flex-col gap-1.5', className].filter(Boolean).join(' ')

  return (
    <div className={containerClass}>
      <label htmlFor={resolvedHtmlFor} className="text-[13px] font-semibold text-muted-foreground">
        {label}
        {required && (
          <span aria-hidden="true" className="ml-0.5 text-danger">
            *
          </span>
        )}
      </label>
      {content}
      {hint && (
        <p id={hintId} className="text-[13px] text-muted-foreground">
          {hint}
        </p>
      )}
      {error && (
        <p id={errorId} role="alert" className="text-[13px] text-danger">
          <InlineCodeText text={error} />
        </p>
      )}
    </div>
  )
}
