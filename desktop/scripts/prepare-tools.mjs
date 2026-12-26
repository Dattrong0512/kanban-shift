// Collects the tools of the verification steps, so that nobody installs them: Z3 and the Playwright CLI.
// Usage: node scripts/prepare-tools.mjs [--arch x64|arm64] [--out <folder>] [--cache <folder>]
// Layout, as the backend expects it: <out>/z3/<version>/z3 and <out>/playwright-cli/<version>/node_modules/...
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { chmodSync, copyFileSync, cpSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { basename, dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { parseArgs } from 'node:util'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const artifacts = join(root, '..', '.artifacts')
const { values } = parseArgs({
  options: {
    arch: { type: 'string', default: process.arch },
    out: { type: 'string' },
    cache: { type: 'string', default: join(artifacts, 'downloads') }
  }
})
const windows = process.platform === 'win32'
const out = resolve(values.out ?? join(artifacts, 'tools', `${process.platform}-${values.arch}`))
const cache = resolve(values.cache)

rmSync(out, { recursive: true, force: true })
mkdirSync(cache, { recursive: true })
await addZ3()
addPlaywright()
console.log(`Prepared ${out}`)

async function addZ3() {
  const { version, assets } = readJson(join(root, 'tools', 'z3.json'))
  const asset = assets[`${process.platform}-${values.arch}`]
  if (!asset) {
    throw new Error(`No Z3 for ${process.platform}-${values.arch}`)
  }

  const name = `z3-${version}-${asset.name}.zip`
  const archive = join(cache, name)
  if (!existsSync(archive) || hashOf(archive) !== asset.sha256) {
    const answer = await fetch(`https://github.com/Z3Prover/z3/releases/download/z3-${version}/${name}`)
    if (!answer.ok) {
      throw new Error(`${name}: ${answer.status}`)
    }

    writeFileSync(archive, Buffer.from(await answer.arrayBuffer()))
  }

  if (hashOf(archive) !== asset.sha256) {
    rmSync(archive)
    throw new Error(`${name} is not the expected file.`)
  }

  const unpacked = mkdtempSync(join(cache, 'z3-'))
  const target = join(out, 'z3', version)
  const program = windows ? 'z3.exe' : 'z3'
  try {
    // The tar of both systems reads ZIP files. A tar of Git on PATH does not.
    execFileSync(windows ? join(process.env.SystemRoot, 'System32', 'tar.exe') : '/usr/bin/tar', ['-xf', archive, '-C', unpacked])
    mkdirSync(target, { recursive: true })
    for (const entry of readdirSync(unpacked, { recursive: true, withFileTypes: true })) {
      // The solver, the C++ runtime it needs on Windows, and its license.
      if (entry.isFile() && (entry.name === program || entry.name === 'LICENSE.txt' || /140.*\.dll$/.test(entry.name))) {
        copyFileSync(join(entry.parentPath, entry.name), join(target, basename(entry.name)))
      }
    }
  } finally {
    rmSync(unpacked, { recursive: true, force: true })
  }

  for (const file of [program, 'LICENSE.txt']) {
    if (!existsSync(join(target, file))) {
      throw new Error(`${name} has no ${file}`)
    }
  }

  if (!windows) {
    chmodSync(join(target, program), 0o755)
  }
}

// The lock file pins every package with its hash, and no install script runs.
function addPlaywright() {
  const version = readJson(join(root, 'tools', 'package.json')).dependencies['@playwright/cli']
  const target = join(out, 'playwright-cli', version)
  mkdirSync(target, { recursive: true })
  for (const file of ['package.json', 'package-lock.json']) {
    cpSync(join(root, 'tools', file), join(target, file))
  }

  execFileSync('npm', ['ci', '--ignore-scripts', '--omit=optional', '--no-bin-links', '--no-audit', '--no-fund'], { cwd: target, stdio: 'inherit', shell: windows })
}

function readJson(file) {
  return JSON.parse(readFileSync(file, 'utf8'))
}

function hashOf(file) {
  return createHash('sha256').update(readFileSync(file)).digest('hex').toUpperCase()
}
