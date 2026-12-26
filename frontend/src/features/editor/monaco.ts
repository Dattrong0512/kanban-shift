import type * as Monaco from 'monaco-editor'
import { ensureGlobalStyleNonce, observeDocumentTheme } from '../agents/terminalTheme'
import { CODE_COLORS } from '../git/diffTheme'

export const LIGHT_THEME_NAME = 'kanbanshift-light'
export const DARK_THEME_NAME = 'kanbanshift-dark'

interface MonacoEnv {
  getWorker: (moduleId: string, label: string) => Worker | Promise<Worker>
}

let monacoPromise: Promise<typeof Monaco> | null = null
let workerConfigured = false
let themeObserverStop: (() => void) | null = null

function readCssToken(style: CSSStyleDeclaration, name: string, fallback: string): string {
  const value = style.getPropertyValue(name).trim()
  return value.length > 0 ? value : fallback
}

function stripHash(color: string): string {
  return color.startsWith('#') ? color.slice(1) : color
}

function buildThemeData(isDark: boolean, root: HTMLElement = document.documentElement): Monaco.editor.IStandaloneThemeData {
  const style = window.getComputedStyle(root)
  const palette = isDark ? CODE_COLORS.dark : CODE_COLORS.light

  const background = readCssToken(style, '--background', palette.background)
  const surface = readCssToken(style, '--surface', isDark ? '#1F1F1F' : '#F6F6F6')
  const foreground = readCssToken(style, '--foreground', palette.text)
  const muted = readCssToken(style, '--muted', isDark ? '#2D2D2D' : '#EBEBEB')
  const mutedForeground = readCssToken(style, '--muted-foreground', isDark ? '#A8A8A8' : '#5A5A5A')
  const border = readCssToken(style, '--border', isDark ? '#343434' : '#E2E2E2')
  const primary = readCssToken(style, '--primary', isDark ? '#E6E6E6' : '#1F1F1F')
  const addBg = readCssToken(style, '--diff-add-bg', isDark ? '#20361D' : '#DDF3D8')
  const delBg = readCssToken(style, '--diff-del-bg', isDark ? '#4B1C1C' : '#FFDEDE')

  return {
    base: isDark ? 'vs-dark' : 'vs',
    inherit: true,
    rules: [
      { token: '', foreground: stripHash(palette.text) },
      { token: 'comment', foreground: stripHash(palette.comment), fontStyle: 'italic' },
      { token: 'string', foreground: stripHash(palette.string) },
      { token: 'number', foreground: stripHash(palette.number) },
      { token: 'keyword', foreground: stripHash(palette.keyword) },
      { token: 'type', foreground: stripHash(palette.type) },
      { token: 'identifier', foreground: stripHash(palette.text) },
      { token: 'tag', foreground: stripHash(palette.tag) },
      { token: 'attribute.name', foreground: stripHash(palette.name) },
      { token: 'attribute.value', foreground: stripHash(palette.string) },
    ],
    colors: {
      'editor.background': background,
      'editor.foreground': foreground,
      'editorGutter.background': background,
      'editorLineNumber.foreground': mutedForeground,
      'editorLineNumber.activeForeground': foreground,
      'editorCursor.foreground': primary,
      'editor.lineHighlightBackground': muted,
      'editor.selectionBackground': isDark ? '#264F78' : '#ADD6FF',
      'editorWidget.background': surface,
      'editorWidget.border': border,
      'input.background': background,
      'input.border': border,
      'input.foreground': foreground,
      'diffEditor.insertedTextBackground': addBg,
      'diffEditor.removedTextBackground': delBg,
      'diffEditor.insertedLineBackground': addBg,
      'diffEditor.removedLineBackground': delBg,
    },
  }
}

export function currentMonacoThemeName(root: HTMLElement = document.documentElement): string {
  return root.classList.contains('dark') ? DARK_THEME_NAME : LIGHT_THEME_NAME
}

export function applyMonacoThemes(monaco: typeof Monaco, root: HTMLElement = document.documentElement): void {
  monaco.editor.defineTheme(LIGHT_THEME_NAME, buildThemeData(false, root))
  monaco.editor.defineTheme(DARK_THEME_NAME, buildThemeData(true, root))
  monaco.editor.setTheme(currentMonacoThemeName(root))
}

function configureWorkers(): void {
  if (workerConfigured) {
    return
  }

  workerConfigured = true
  const env: MonacoEnv = {
    async getWorker(_moduleId: string, label: string): Promise<Worker> {
      if (label === 'json') {
        const mod = await import('monaco-editor/language/json/json.worker.js?worker')
        return new mod.default()
      }

      if (label === 'css' || label === 'scss' || label === 'less') {
        const mod = await import('monaco-editor/language/css/css.worker.js?worker')
        return new mod.default()
      }

      if (label === 'html' || label === 'handlebars' || label === 'razor') {
        const mod = await import('monaco-editor/language/html/html.worker.js?worker')
        return new mod.default()
      }

      if (label === 'typescript' || label === 'javascript') {
        const mod = await import('monaco-editor/language/typescript/ts.worker.js?worker')
        return new mod.default()
      }

      const mod = await import('monaco-editor/editor/editor.worker.js?worker')
      return new mod.default()
    },
  }

  ;(globalThis as unknown as { MonacoEnvironment: MonacoEnv }).MonacoEnvironment = env
}

/**
 * Lazily imports Monaco Editor, stamps the per-request CSP style nonce on injected `<style>` elements,
 * wires Vite `?worker` language workers, and keeps themes synced with document light/dark tokens.
 */
export async function loadMonaco(): Promise<typeof Monaco> {
  ensureGlobalStyleNonce()
  configureWorkers()

  if (!monacoPromise) {
    monacoPromise = import('monaco-editor').then((monaco) => {
      applyMonacoThemes(monaco)

      if (!themeObserverStop) {
        themeObserverStop = observeDocumentTheme(() => {
          applyMonacoThemes(monaco)
        })
      }

      return monaco
    })
  }

  return monacoPromise
}

export function languageForPath(path: string): string {
  const name = path.split('/').pop()?.toLowerCase() ?? ''
  const dot = name.lastIndexOf('.')

  if (dot < 0) {
    return 'plaintext'
  }

  const ext = name.slice(dot + 1)
  switch (ext) {
    case 'ts':
    case 'mts':
    case 'cts':
    case 'tsx':
      return 'typescript'
    case 'js':
    case 'mjs':
    case 'cjs':
    case 'jsx':
      return 'javascript'
    case 'json':
    case 'jsonc':
      return 'json'
    case 'css':
      return 'css'
    case 'scss':
      return 'scss'
    case 'less':
      return 'less'
    case 'html':
    case 'htm':
      return 'html'
    case 'xml':
    case 'svg':
    case 'csproj':
      return 'xml'
    case 'md':
    case 'mdx':
      return 'markdown'
    case 'cs':
    case 'csx':
      return 'csharp'
    case 'sql':
      return 'sql'
    case 'yml':
    case 'yaml':
      return 'yaml'
    case 'sh':
    case 'bash':
    case 'zsh':
      return 'shell'
    case 'ps1':
    case 'psm1':
      return 'powershell'
    default:
      return 'plaintext'
  }
}

export function resetMonacoForTests(): void {
  themeObserverStop?.()
  themeObserverStop = null
  monacoPromise = null
  workerConfigured = false
}
