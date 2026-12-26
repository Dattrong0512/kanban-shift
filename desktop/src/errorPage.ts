import type { Problem } from './problem'

// The buttons are plain links, so the page needs no script and no access to the app. ".invalid" never exists as a real site.
const ACTIONS = 'https://action.kanbanshift.invalid/'
export type PageAction = 'retry' | 'quit'

export function readAction(url: string): PageAction | null {
  if (url === `${ACTIONS}retry`) {
    return 'retry'
  }

  return url === `${ACTIONS}quit` ? 'quit' : null
}

export function errorPage({ message, hint }: Problem): string {
  return page(`<h1>${escape(message)}</h1>
<p>${escape(hint)}</p>
<nav><a class="main" href="${ACTIONS}retry">Try again</a><a href="${ACTIONS}quit">Quit</a></nav>`)
}

export function startPage(): string {
  return page('<h1 role="status">KanbanShift starts…</h1>')
}

function page(content: string): string {
  const html = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
<title>KanbanShift</title>
<style>
:root { color-scheme: light dark; --text: light-dark(#1f1f1f, #f2f2f2); --soft: light-dark(#5c5c5c, #b5b5b5); --back: light-dark(#ffffff, #1b1b1b); --line: light-dark(#8a8a8a, #808080); --main: #4f46e5; }
body { margin: 0; min-height: 100vh; display: grid; place-content: center; justify-items: center; gap: 12px; padding: 24px; box-sizing: border-box; text-align: center; font: 15px/1.5 system-ui, sans-serif; color: var(--text); background: var(--back); }
h1 { margin: 0; font-size: 20px; font-weight: 600; }
p { margin: 0; max-width: 60ch; color: var(--soft); overflow-wrap: anywhere; }
nav { display: flex; gap: 8px; margin-top: 12px; }
a { padding: 8px 16px; border: 1px solid var(--line); border-radius: 8px; color: inherit; text-decoration: none; }
a.main { border-color: var(--main); background: var(--main); color: #ffffff; }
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
