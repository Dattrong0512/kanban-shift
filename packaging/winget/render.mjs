// Renders WinGet manifests for a release: node render.mjs <version> <sha256> <outDir>
// Output follows the winget-pkgs layout: manifests/d/Dattrong0512/KanbanShift/<version>/
import { mkdirSync, readFileSync, readdirSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const [version, sha256, outDir] = process.argv.slice(2)
if (!/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$/.test(version ?? '') || !/^[0-9a-fA-F]{64}$/.test(sha256 ?? '') || !outDir) {
  console.error('usage: node render.mjs <version> <sha256> <outDir>')
  process.exit(2)
}
const here = dirname(fileURLToPath(import.meta.url))
const values = {
  VERSION: version,
  SHA256: sha256.toUpperCase(),
  URL: `https://github.com/Dattrong0512/kanban-shift/releases/download/v${version}/kanban-shift-${version}-win-x64.exe`,
  RELEASE_DATE: new Date().toISOString().slice(0, 10),
}
const target = join(outDir, 'manifests', 'd', 'Dattrong0512', 'KanbanShift', version)
mkdirSync(target, { recursive: true })
for (const f of readdirSync(here).filter((f) => f.endsWith('.yaml.tmpl'))) {
  const text = readFileSync(join(here, f), 'utf8').replace(/\{\{(\w+)\}\}/g, (_, k) => {
    if (!(k in values)) throw new Error(`unknown placeholder ${k} in ${f}`)
    return values[k]
  })
  writeFileSync(join(target, f.replace('.tmpl', '')), text)
}
console.log(target)
