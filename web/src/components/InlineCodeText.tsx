import { Fragment } from 'react'

export interface InlineCodeTextProps {
  text: string
  codeClassName?: string
}

/**
 * Renders inline backtick-wrapped commands or tokens (such as `` `git remote add origin <url>` ``)
 * as real `<code>` elements without raw backticks or `dangerouslySetInnerHTML`.
 */
export function InlineCodeText({
  text,
  codeClassName = 'rounded-md bg-muted px-1 py-0.5 font-mono text-[12.5px] text-foreground',
}: InlineCodeTextProps) {
  if (!text.includes('`')) {
    return <>{text}</>
  }

  const parts: { kind: 'text' | 'code'; value: string }[] = []
  const pattern = /`([^`\r\n]+)`/g
  let cursor = 0
  let match = pattern.exec(text)

  while (match !== null) {
    if (match.index > cursor) {
      parts.push({ kind: 'text', value: text.slice(cursor, match.index) })
    }

    parts.push({ kind: 'code', value: match[1] ?? '' })
    cursor = match.index + match[0].length
    match = pattern.exec(text)
  }

  if (cursor < text.length) {
    parts.push({ kind: 'text', value: text.slice(cursor) })
  }

  if (parts.length === 0) {
    return <>{text}</>
  }

  return (
    <>
      {parts.map((part, index) => {
        if (part.kind === 'code') {
          return (
            <code key={index} className={codeClassName}>
              {part.value}
            </code>
          )
        }

        return <Fragment key={index}>{part.value}</Fragment>
      })}
    </>
  )
}
