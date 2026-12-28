import { Suspense } from 'react'
import { preloadable } from '../../lib/preloadable'
import { stripAnsi } from './AnsiText'

const MarkdownScreen = preloadable(() => import('./Markdown').then((m) => ({ default: m.Markdown })))

/** Fetches the Markdown code ahead of the first message, so the text is formatted as soon as it is shown. */
export const preloadMarkdown = MarkdownScreen.preload

/** `Markdown` for screens that are there at startup. Until its code has loaded, the text is shown as it is. */
export function LazyMarkdown({ text }: { text: string }) {
  return (
    <Suspense fallback={<div className="whitespace-pre-wrap break-words text-foreground">{stripAnsi(text)}</div>}>
      <MarkdownScreen text={text} />
    </Suspense>
  )
}
