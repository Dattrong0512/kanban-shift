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
    <a href={href} target="_blank" rel="noreferrer noopener" className="text-link underline">
      {children}
    </a>
  ),
  img: ({ src, alt }) =>
    typeof src === 'string' && src ? (
      <a href={src} target="_blank" rel="noreferrer noopener" className="text-link underline">
        [image: {alt || src}]
      </a>
    ) : (
      <span>[image: {alt}]</span>
    ),
  h1: ({ children }) => <p className="mb-1 mt-2 text-[14px] font-semibold">{children}</p>,
  h2: ({ children }) => <p className="mb-1 mt-2 text-[14px] font-semibold">{children}</p>,
  h3: ({ children }) => <p className="mb-1 mt-2 text-[13px] font-semibold">{children}</p>,
  h4: ({ children }) => <p className="mb-1 mt-2 text-[13px] font-semibold">{children}</p>,
  p: ({ children }) => <p className="my-1">{children}</p>,
  ul: ({ children }) => <ul className="my-1 list-disc pl-5">{children}</ul>,
  ol: ({ children }) => <ol className="my-1 list-decimal pl-5">{children}</ol>,
  li: ({ children }) => <li className="my-0.5">{children}</li>,
  blockquote: ({ children }) => <blockquote className="my-1 border-l-2 border-border pl-2 text-muted-foreground">{children}</blockquote>,
  pre: ({ children }) => <pre className="my-1 overflow-x-auto rounded-card bg-muted p-2 font-mono text-[12px]">{children}</pre>,
  code: ({ className, children }) => (
    <code className={className ? `${className} font-mono` : 'rounded-badge bg-muted px-1 font-mono text-[12px]'}>{children}</code>
  ),
  table: ({ children }) => (
    <div className="my-1 overflow-x-auto">
      <table className="border-collapse text-[12px]">{children}</table>
    </div>
  ),
  th: ({ children }) => <th className="border border-border px-2 py-1 text-left font-semibold">{children}</th>,
  td: ({ children }) => <td className="border border-border px-2 py-1 align-top">{children}</td>,
  hr: () => <hr className="my-2 border-border" />,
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
    <div className={`break-words ${className ?? ''}`}>
      <ReactMarkdown remarkPlugins={[remarkGfm]} skipHtml urlTransform={urlTransform} components={components}>
        {clean}
      </ReactMarkdown>
    </div>
  )
})
