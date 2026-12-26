// Bundles the main process and the preload script into dist/.
import { rmSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { build } from 'esbuild'

const root = dirname(fileURLToPath(import.meta.url))
const out = join(root, 'dist')
const shared = { bundle: true, platform: 'node', format: 'cjs', target: 'node24', external: ['electron'], legalComments: 'inline', logLevel: 'warning' }

rmSync(out, { recursive: true, force: true })
await build({
  ...shared,
  entryPoints: [join(root, 'src', 'main.ts')],
  outfile: join(out, 'main.cjs'),
  define: { 'import.meta.dirname': '__dirname' }
})
await build({ ...shared, entryPoints: [join(root, 'src', 'preload.ts')], outfile: join(out, 'preload.cjs') })
console.log(`Built the desktop app in ${out}`)
