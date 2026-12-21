import { memo } from 'react'
import ReactMarkdown, { defaultUrlTransform, type Components } from 'react-markdown'
import remarkGfm from 'remark-gfm'
import { stripAnsi } from './AnsiText'

/**
 * D12: Markdown from AI, Jira and tool output is untrusted. Raw HTML is dropped (never rendered), unsafe URL schemes are removed,
 * links open outside the app without a referrer, and images are NOT loaded: a remote image URL written by a prompt-injected agent
 * could carry data out, so it is shown as a plain link the user can choose to open.
 */
const components: Components = {
  a: ({ href, children }) => (
    <a href={href} target="_blank" rel="noreferrer noopener" className="text-link underline decoration-link/40 underline-offset-2 hover:decoration-link">
      {children}
    </a>
  ),
  img: ({ src, alt }) =>
    typeof src === 'string' && src ? (
      <a href={src} target="_blank" rel="noreferrer noopener" className="text-link underline decoration-link/40 underline-offset-2 hover:decoration-link">
        [image: {alt || src}]
      </a>
    ) : (
      <span>[image: {alt}]</span>
    ),
  h1: ({ children }) => <p className="mb-1.5 mt-3 text-[15px] font-semibold tracking-[-0.015em] text-foreground first:mt-0">{children}</p>,
  h2: ({ children }) => <p className="mb-1.5 mt-3 text-[14.5px] font-semibold tracking-[-0.015em] text-foreground first:mt-0">{children}</p>,
  h3: ({ children }) => <p className="mb-1 mt-2.5 text-[13.5px] font-semibold tracking-[-0.01em] text-foreground first:mt-0">{children}</p>,
  h4: ({ children }) => <p className="mb-1 mt-2 text-[13px] font-semibold text-foreground first:mt-0">{children}</p>,
  p: ({ children }) => <p className="my-2 first:mt-0 last:mb-0">{children}</p>,
  ul: ({ children }) => <ul className="my-2 list-disc space-y-1 pl-5 first:mt-0 last:mb-0">{children}</ul>,
  ol: ({ children }) => <ol className="my-2 list-decimal space-y-1 pl-5 first:mt-0 last:mb-0">{children}</ol>,
  li: ({ children }) => <li className="leading-[1.65]">{children}</li>,
  blockquote: ({ children }) => <blockquote className="my-2 border-l-2 border-border pl-3 text-muted-foreground">{children}</blockquote>,
  pre: ({ children }) => (
    <pre className="my-2.5 overflow-x-auto rounded-card border border-border bg-surface p-3 font-mono text-[12.5px] leading-[1.6]">{children}</pre>
  ),
  code: ({ className, children }) => (
    <code
      className={
        className
          ? `${className} font-mono`
          : 'rounded-md border border-border/70 bg-muted px-1.5 py-0.5 font-mono text-[12.5px] text-foreground'
      }
    >
      {children}
    </code>
  ),
  table: ({ children }) => (
    <div className="my-2 overflow-x-auto">
      <table className="border-collapse text-[13px]">{children}</table>
    </div>
  ),
  th: ({ children }) => <th className="border border-border bg-surface px-2.5 py-1.5 text-left font-semibold text-foreground">{children}</th>,
  td: ({ children }) => <td className="border border-border px-2.5 py-1.5 align-top">{children}</td>,
  hr: () => <hr className="my-3 border-border" />,
}

const allowed = ['http:', 'https:', 'mailto:']

function urlTransform(url: string): string {
  const safe = defaultUrlTransform(url)

  if (!safe) {
    return ''
  }

  // Relative links have no meaning inside the app; keep only absolute web and mail links.
  try {
    return allowed.includes(new URL(safe).protocol) ? safe : ''
  } catch {
    return ''
  }
}

export const Markdown = memo(function Markdown({ text, className }: { text: string; className?: string }) {
  const clean = stripAnsi(text)
  return (
    <div className={`break-words leading-[1.65] text-foreground ${className ?? ''}`}>
      <ReactMarkdown remarkPlugins={[remarkGfm]} skipHtml urlTransform={urlTransform} components={components}>
        {clean}
      </ReactMarkdown>
    </div>
  )
})
