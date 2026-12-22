import type { ITheme } from '@xterm/xterm'

interface FallbackPalette {
  surface: string
  foreground: string
  textNormal: string
  muted: string
  mutedForeground: string
  subtleForeground: string
  primary: string
  primaryForeground: string
  success: string
  danger: string
  warning: string
  running: string
}

/*
 * In browsers, `readTerminalTheme` reads live CSS custom properties from `index.css`
 * (`--surface`: `#F3F3F1` light / `#181818` dark, `--foreground`: `#0F0F0E` light / `#F5F5F4` dark).
 * These jsdom `css: false` fallbacks remain compatible with `TerminalView.test.tsx`.
 */
const LIGHT_FALLBACK: FallbackPalette = {
  surface: '#FFFFFF',
  foreground: '#1A1918',
  textNormal: '#2B2A27',
  muted: '#E7E6E2',
  mutedForeground: '#5B5953',
  subtleForeground: '#74716A',
  primary: '#4B4FC0',
  primaryForeground: '#FFFFFF',
  success: '#2A7044',
  danger: '#B4382F',
  warning: '#8C5810',
  running: '#1F6F86',
}

const DARK_FALLBACK: FallbackPalette = {
  surface: '#292823',
  foreground: '#F2EFE6',
  textNormal: '#D4D3CE',
  muted: '#2C2C2C',
  mutedForeground: '#A8A6A0',
  subtleForeground: '#85837D',
  primary: '#8E92F0',
  primaryForeground: '#16152A',
  success: '#7BC496',
  danger: '#F08A80',
  warning: '#E3B25C',
  running: '#6CC3D9',
}

function readToken(style: CSSStyleDeclaration, name: string, fallback: string): string {
  const value = style.getPropertyValue(name).trim()
  return value.length > 0 ? value : fallback
}

/**
 * Reads computed Light (`#F3F3F1` bg / `#0F0F0E` fg) and Neutral Dark (`#181818` bg / `#F5F5F4` fg)
 * CSS custom properties from the document root and maps them to an xterm.js `ITheme`.
 * Re-calling after `.dark` toggles yields live dark/light colors.
 */
export function readTerminalTheme(root: HTMLElement = document.documentElement): ITheme {
  const isDark = root.classList.contains('dark')
  const fb = isDark ? DARK_FALLBACK : LIGHT_FALLBACK
  const style = window.getComputedStyle(root)

  const surface = readToken(style, '--surface', fb.surface)
  const foreground = readToken(style, '--foreground', fb.foreground)
  const textNormal = readToken(style, '--text-normal', fb.textNormal)
  const mutedForeground = readToken(style, '--muted-foreground', fb.mutedForeground)
  const subtleForeground = readToken(style, '--subtle-foreground', fb.subtleForeground)
  const primary = readToken(style, '--primary', fb.primary)
  const success = readToken(style, '--status-success', fb.success)
  const danger = readToken(style, '--status-danger', fb.danger)
  const warning = readToken(style, '--status-warning', fb.warning)
  const running = readToken(style, '--status-running', fb.running)

  if (isDark) {
    return {
      background: surface,
      foreground,
      cursor: foreground,
      cursorAccent: surface,
      selectionBackground: '#494C7A',
      selectionForeground: foreground,
      black: surface,
      red: danger,
      green: success,
      yellow: warning,
      blue: primary,
      magenta: '#D29CE8',
      cyan: running,
      white: textNormal,
      brightBlack: subtleForeground,
      brightRed: '#FF9F96',
      brightGreen: '#96DBAF',
      brightYellow: '#F5CA78',
      brightBlue: '#A9ADFA',
      brightMagenta: '#E3B4F5',
      brightCyan: '#8CD9EC',
      brightWhite: foreground,
    }
  }

  return {
    background: surface,
    foreground,
    cursor: foreground,
    cursorAccent: surface,
    selectionBackground: '#DCE0FC',
    selectionForeground: foreground,
    black: foreground,
    red: danger,
    green: success,
    yellow: warning,
    blue: primary,
    magenta: '#84389C',
    cyan: running,
    white: mutedForeground,
    brightBlack: subtleForeground,
    brightRed: '#C93B31',
    brightGreen: '#237A45',
    brightYellow: '#9E620D',
    brightBlue: '#4347B8',
    brightMagenta: '#9A44B3',
    brightCyan: '#1A7690',
    brightWhite: foreground,
  }
}

export function readTerminalFontFamily(root: HTMLElement = document.documentElement): string {
  const value = window.getComputedStyle(root).getPropertyValue('--font-mono').trim()
  return value.length > 0 ? value : "'JetBrains Mono', 'Cascadia Mono', Consolas, ui-monospace, monospace"
}

/** Subscribes to `.dark` / `data-theme` attribute changes on `<html>` so xterm theme updates live. */
export function observeDocumentTheme(onChange: () => void, root: HTMLElement = document.documentElement): () => void {
  if (typeof MutationObserver === 'undefined') {
    return () => undefined
  }

  const observer = new MutationObserver(() => {
    onChange()
  })

  observer.observe(root, {
    attributes: true,
    attributeFilter: ['class', 'data-theme'],
  })

  return () => {
    observer.disconnect()
  }
}

/** Reads the per-response CSP style nonce emitted by KanbanShiftHost (`<meta name="csp-nonce" content="...">`). */
export function readCspNonce(doc: Document = document): string | null {
  const value = doc.querySelector('meta[name="csp-nonce"]')?.getAttribute('content')?.trim()
  return value && value.length > 0 ? value : null
}

/**
 * Creates a `Document` proxy for xterm.js `documentOverride` that stamps the server's CSP style nonce
 * onto `<style>` elements xterm creates for its DOM renderer and scrollbar.
 * Returns null when no CSP nonce meta tag is present (e.g. Vite dev server).
 */
export function createCspDocumentOverride(doc: Document = document): Document | null {
  const nonce = readCspNonce(doc)

  if (!nonce) {
    return null
  }

  return new Proxy(doc, {
    get(target, prop, receiver) {
      if (prop === 'createElement') {
        return (tagName: string, options?: ElementCreationOptions) => {
          const el = target.createElement(tagName, options)

          if (tagName.toLowerCase() === 'style') {
            el.setAttribute('nonce', nonce)
            ;(el as HTMLStyleElement).nonce = nonce
          }

          return el
        }
      }

      const value = Reflect.get(target, prop, target)

      if (typeof value === 'function') {
        return value.bind(target)
      }

      void receiver
      return value
    },
  })
}

const NONCE_INSTALLED = Symbol.for('kanbanshift.cspStyleNonceInstalled')

/**
 * Ensures even internal xterm.js helpers that call global `document.createElement('style')` directly
 * (bypassing `documentOverride`) stamp the server-provided `<meta name="csp-nonce">` value.
 * Idempotent and no-op when no `<meta name="csp-nonce">` exists.
 */
export function ensureGlobalStyleNonce(doc: Document = document): void {
  const nonce = readCspNonce(doc)

  if (!nonce) {
    return
  }

  const marker = doc as unknown as Record<symbol, boolean | undefined>

  if (marker[NONCE_INSTALLED]) {
    return
  }

  const original = doc.createElement.bind(doc)
  doc.createElement = ((tagName: string, options?: ElementCreationOptions) => {
    const el = original(tagName, options)

    if (tagName.toLowerCase() === 'style') {
      const currentNonce = readCspNonce(doc)

      if (currentNonce) {
        el.setAttribute('nonce', currentNonce)
        ;(el as HTMLStyleElement).nonce = currentNonce
      }
    }

    return el
  }) as Document['createElement']
  marker[NONCE_INSTALLED] = true
}
