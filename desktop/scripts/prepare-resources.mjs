// Collects what the desktop app starts, into resources/<arch>: the backend, the terminal daemon with a Node program, Z3 and the Playwright CLI.
// Usage: node scripts/prepare-resources.mjs [--arch x64|arm64] [--backend <publish folder>] [--daemon <dist folder>] [--tools <folder>] [--node <program>]
import { execFileSync } from 'node:child_process'
import { chmodSync, cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { parseArgs } from 'node:util'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const { values } = parseArgs({
  options: {
    arch: { type: 'string', default: process.arch },
    backend: { type: 'string', default: join(root, '..', '.artifacts', 'publish') },
    daemon: { type: 'string', default: join(root, '..', 'terminal-daemon', 'dist') },
    tools: { type: 'string' },
    node: { type: 'string', default: process.execPath }
  }
})
const windows = process.platform === 'win32'
const exe = windows ? '.exe' : ''
const backend = resolve(values.backend)
const daemon = resolve(values.daemon)
const tools = resolve(values.tools ?? join(root, '..', '.artifacts', 'tools', `${process.platform}-${values.arch}`))
const node = resolve(values.node)
const out = join(root, 'resources', values.arch)

need(join(backend, `kanban-shift${exe}`), 'Publish the backend first: dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o .artifacts/publish')
need(join(daemon, 'daemon.cjs'), 'Build the daemon first: npm run build in terminal-daemon')
need(join(daemon, 'node_modules', 'node-pty', 'prebuilds', `${process.platform}-${values.arch}`), `Build the daemon with --arch ${values.arch}`)
need(join(tools, 'z3'), 'Get the tools first: node scripts/prepare-tools.mjs')
need(join(tools, 'playwright-cli'), 'Get the tools first: node scripts/prepare-tools.mjs')
checkNode()

rmSync(out, { recursive: true, force: true })
mkdirSync(out, { recursive: true })
cpSync(backend, join(out, 'backend'), { recursive: true, filter: (path) => !/\.(pdb|xml|dbg)$/.test(path) })
cpSync(daemon, join(out, 'terminal-daemon'), { recursive: true })
cpSync(tools, join(out, 'tools'), { recursive: true })
cpSync(node, join(out, 'terminal-daemon', `node${exe}`))
copyNodeLicense()
writeMacIcon()
if (!windows) {
  chmodSync(join(out, 'backend', 'kanban-shift'), 0o755)
  chmodSync(join(out, 'terminal-daemon', 'node'), 0o755)
}

console.log(`Prepared ${out}`)

function need(path, help) {
  if (!existsSync(path)) {
    throw new Error(`Not found: ${path}\n${help}`)
  }
}

function checkNode() {
  const [version, arch] = execFileSync(node, ['-p', 'process.versions.node + " " + process.arch'], { encoding: 'utf8' }).trim().split(' ')
  if (arch !== values.arch || Number(version.split('.')[0]) < 22) {
    throw new Error(`${node} is Node ${version} for ${arch}. Needed: Node 22 or newer for ${values.arch}. Give another one with --node.`)
  }
}

// The Windows icon has a PNG of 256 pixels as its last and largest picture. An .icns file is a header around the same PNG.
function writeMacIcon() {
  const ico = readFileSync(join(root, '..', 'backend', 'KanbanShift', 'Assets', 'kanbanshift.ico'))
  const entry = 6 + 16 * (ico.readUInt16LE(4) - 1)
  const start = ico.readUInt32LE(entry + 12)
  const png = ico.subarray(start, start + ico.readUInt32LE(entry + 8))
  if (ico[entry] !== 0 || png.readUInt32BE(0) !== 0x89504e47) {
    throw new Error('The last picture of kanbanshift.ico must be a PNG of 256 pixels.')
  }

  const header = Buffer.alloc(16)
  header.write('icns', 0, 'latin1')
  header.writeUInt32BE(png.length + 16, 4)
  header.write('ic08', 8, 'latin1')
  header.writeUInt32BE(png.length + 8, 12)
  writeFileSync(join(root, 'build', 'icon.icns'), Buffer.concat([header, png]))
}

// Beside the program on Windows, one folder above "bin" on macOS.
function copyNodeLicense() {
  const license = [join(dirname(node), 'LICENSE'), join(dirname(node), '..', 'LICENSE')].find((path) => existsSync(path))
  if (!license) {
    throw new Error(`No LICENSE beside ${node}. Use Node from an official archive: its license must be part of the app.`)
  }

  cpSync(license, join(out, 'terminal-daemon', 'NODE-LICENSE'))
}
