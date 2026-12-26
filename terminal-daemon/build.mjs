// Bundles the daemon into <out>/daemon.cjs and copies node-pty beside it, with the native files of one platform only.
// Usage: node build.mjs [--platform win32|darwin] [--arch x64|arm64] [--out dist] [--version 1.2.3]
import { chmodSync, cpSync, existsSync, mkdirSync, readFileSync, rmSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { parseArgs } from 'node:util'
import { build } from 'esbuild'

const root = dirname(fileURLToPath(import.meta.url))
const { values } = parseArgs({
  options: {
    platform: { type: 'string', default: process.platform },
    arch: { type: 'string', default: process.arch },
    out: { type: 'string', default: join(root, 'dist') },
    version: { type: 'string' }
  }
})
const out = resolve(values.out)
const version = values.version ?? JSON.parse(readFileSync(join(root, 'package.json'), 'utf8')).version
const target = `${values.platform}-${values.arch}`
const source = join(root, 'node_modules', 'node-pty')
const prebuild = join(source, 'prebuilds', target)
if (!existsSync(prebuild)) {
  throw new Error(`node-pty has no program for ${target}.`)
}

rmSync(out, { recursive: true, force: true })
mkdirSync(out, { recursive: true })
await build({
  entryPoints: [join(root, 'src', 'main.ts')],
  outfile: join(out, 'daemon.cjs'),
  bundle: true,
  platform: 'node',
  format: 'cjs',
  target: 'node22',
  external: ['node-pty'],
  define: { DAEMON_VERSION: JSON.stringify(version) },
  legalComments: 'inline',
  logLevel: 'warning'
})

const copy = join(out, 'node_modules', 'node-pty')
for (const file of ['package.json', 'LICENSE']) {
  cpSync(join(source, file), join(copy, file))
}

// Only what the daemon uses. Not needed: tests, source maps, debug symbols, winpty for old Windows versions, and the newer console host.
const nativeFiles = { win32: ['conpty.node'], darwin: ['pty.node', 'spawn-helper'] }
cpSync(join(source, 'lib'), join(copy, 'lib'), { recursive: true, filter: (path) => !/\.(test\.js|map)$/.test(path) })
for (const file of nativeFiles[values.platform]) {
  cpSync(join(prebuild, file), join(copy, 'prebuilds', target, file))
}

if (values.platform === 'darwin') {
  chmodSync(join(copy, 'prebuilds', target, 'spawn-helper'), 0o755)
}

console.log(`Built the terminal daemon ${version} for ${target} in ${out}`)
