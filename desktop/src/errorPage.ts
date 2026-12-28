import type { Language } from './contract'
import type { Problem } from './problem'
import { say, translate } from './text'

// The buttons are plain links, so the page needs no script and no access to the app. ".invalid" never exists as a real site.
const ACTIONS = 'https://action.kanbanshift.invalid/'
export type PageAction = 'retry' | 'quit'

export function readAction(url: string): PageAction | null {
  if (url === `${ACTIONS}retry`) {
    return 'retry'
  }

  return url === `${ACTIONS}quit` ? 'quit' : null
}

export function errorPage({ what, how }: Problem, language: Language = 'en'): string {
  return page(language, `<h1>${escape(say(language, what))}</h1>
<p>${escape(say(language, how))}</p>
<nav><a class="main" href="${ACTIONS}retry">${escape(translate(language, 'action.retry'))}</a><a href="${ACTIONS}quit">${escape(translate(language, 'action.quit'))}</a></nav>`)
}

export function startPage(language: Language = 'en'): string {
  return page(language, `<svg width="48" height="48" viewBox="0 0 32 32" aria-hidden="true">
<rect width="32" height="32" rx="7" fill="#4F46E5"/><rect x="7" y="8" width="5" height="16" rx="1.5" fill="white"/>
<rect x="13.5" y="8" width="5" height="10" rx="1.5" fill="white" opacity=".8"/>
<path d="M20 8h3.5a1.5 1.5 0 0 1 1.5 1.5v3.2L21.6 16 25 19.3v3.2a1.5 1.5 0 0 1-1.5 1.5H20z" fill="white" opacity=".6"/>
</svg><h1>KanbanShift</h1><div class="loading" role="status"><span aria-hidden="true"></span>${escape(translate(language, 'start.loading'))}</div>`)
}

function page(language: Language, content: string): string {
  const html = `<!doctype html>
<html lang="${language}">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
<title>KanbanShift</title>
<style>
:root { color-scheme: light dark; --text: light-dark(#211b30, #f3f4f6); --soft: light-dark(#645a74, #9ca3af); --back: light-dark(#faf9fd, #0c0d12); --line: light-dark(#79698d, #747c93); --main: light-dark(#6d3ecc, #8b5cf6); --action-text: light-dark(#ffffff, #0c0d12); }
body { margin: 0; min-height: 100vh; display: grid; place-content: center; justify-items: center; gap: 12px; padding: 24px; box-sizing: border-box; text-align: center; font: 14px/1.5 system-ui, sans-serif; color: var(--text); background: radial-gradient(ellipse at 50% 30%, color-mix(in srgb, var(--main) 12%, transparent), transparent 55%), var(--back); }
h1 { margin: 0; font-size: 24px; font-weight: 600; }
p { margin: 0; max-width: 60ch; color: var(--soft); overflow-wrap: anywhere; }
.loading { display: flex; align-items: center; gap: 8px; color: var(--soft); }
.loading span { width: 12px; height: 12px; border: 2px solid var(--line); border-top-color: var(--main); border-radius: 50%; animation: spin 800ms linear infinite; }
@keyframes spin { to { transform: rotate(360deg); } }
@media (prefers-reduced-motion: reduce) { .loading span { animation: none; } }
nav { display: flex; gap: 8px; margin-top: 12px; }
a { padding: 8px 16px; border: 1px solid var(--line); border-radius: 8px; color: inherit; text-decoration: none; }
a.main { border-color: var(--main); background: var(--main); color: var(--action-text); }
a:focus-visible { outline: 3px solid var(--text); outline-offset: 2px; }
</style>
</head>
<body>
${content}
</body>
</html>`
  return `data:text/html;charset=utf-8,${encodeURIComponent(html)}`
}

function escape(text: string): string {
  return text.replace(/[&<>"']/g, (character) => `&#${character.charCodeAt(0)};`)
}
