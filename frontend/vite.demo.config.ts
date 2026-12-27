import { readFileSync, rmSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { mergeConfig, type Plugin } from 'vite'
import app from './vite.config'

const here = (path: string) => fileURLToPath(new URL(path, import.meta.url))

/** The sample files need only these languages. The page stays small. */
const fewLanguages: Plugin = {
  name: 'few-languages',
  load: (id) => {
    const file = id.replace(/\\/g, '/')
    return file.endsWith('/features/git/diffLanguages.ts')
      ? readFileSync(file, 'utf8').replace(/^.*import\('@shikijs\/langs\/(?!(?:typescript|json|markdown)').*$/gm, '')
      : null
  },
}

/** The editor colors the sample files, but does not check them. The language services are ten times the size of the page. */
const smallEditor: Plugin = {
  name: 'small-editor',
  load: (id) => {
    const file = id.replace(/\\/g, '/')
    return file.endsWith('/features/editor/monaco.ts')
      ? readFileSync(file, 'utf8')
          .replace(/ {6}if \(label === [^{]*\{[^}]*\}\r?\n/g, '')
          .replace("import('monaco-editor')", "import('../../demo/monaco')")
      : null
  },
}

/** Only the letters of the sample text, in the format that every current browser reads. */
const fewFonts: Plugin = {
  name: 'few-fonts',
  generateBundle: (_, bundle) => {
    for (const file of Object.keys(bundle)) {
      if (/\.woff$/.test(file) || (/\.woff2$/.test(file) && !/-latin-(?:\d|wght)|(?:^|\/)geist-mono-extra-wght/.test(file))) {
        delete bundle[file]
      }
    }
  },
}

const removeOldBuild: Plugin = {
  name: 'remove-old-build',
  buildStart: () => rmSync(here('../docs/demo'), { recursive: true, force: true }),
}

// docs/demo.html: the real app with a recording in place of the server. Build it with `npm run build:demo`.
export default mergeConfig(app, {
  base: './',
  plugins: [removeOldBuild, fewLanguages, smallEditor, fewFonts],
  resolve: { alias: { '@microsoft/signalr': here('./src/demo/signalr.ts') } },
  build: {
    outDir: '../docs',
    emptyOutDir: false,
    assetsDir: 'demo',
    rolldownOptions: { input: here('./demo.html') },
  },
})
