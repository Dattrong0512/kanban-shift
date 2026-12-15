'use strict'
// npm launcher for kanban-shift.exe. No dependencies. The binary is downloaded once per version from GitHub Releases
// and verified against the SHA-256 shipped *inside this npm package* (checksums.json is written by the release workflow),
// so a tampered download is rejected even if the release asset were replaced.

const crypto = require('node:crypto')
const fs = require('node:fs')
const https = require('node:https')
const os = require('node:os')
const path = require('node:path')

const REPO = 'Dattrong0512/kanban-shift'
const ALLOWED_HOSTS = new Set(['github.com', 'objects.githubusercontent.com', 'release-assets.githubusercontent.com'])

function releaseUrl(version, file) {
  return `https://github.com/${REPO}/releases/download/v${encodeURIComponent(version)}/${encodeURIComponent(file)}`
}

function cacheDir(version, env = process.env) {
  const base = env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local')
  return path.join(base, 'KanbanShift', 'bin', version)
}

function sha256File(file) {
  return new Promise((resolve, reject) => {
    const hash = crypto.createHash('sha256')
    fs.createReadStream(file)
      .on('error', reject)
      .on('data', (d) => hash.update(d))
      .on('end', () => resolve(hash.digest('hex')))
  })
}

function download(url, dest, onProgress, redirects = 0) {
  return new Promise((resolve, reject) => {
    const u = new URL(url)
    if (u.protocol !== 'https:' || !ALLOWED_HOSTS.has(u.hostname)) return reject(new Error(`Refusing to download from ${u.host}`))
    const req = https.get(u, { headers: { 'User-Agent': 'kanban-shift-npm' } }, (res) => {
      if ([301, 302, 303, 307, 308].includes(res.statusCode) && res.headers.location) {
        res.resume()
        if (redirects > 5) return reject(new Error('Too many redirects'))
        return resolve(download(new URL(res.headers.location, u).toString(), dest, onProgress, redirects + 1))
      }
      if (res.statusCode !== 200) {
        res.resume()
        return reject(new Error(`Download failed: HTTP ${res.statusCode} for ${url}`))
      }
      const total = Number(res.headers['content-length'] || 0)
      let received = 0
      const out = fs.createWriteStream(dest, { mode: 0o755 })
      res.on('data', (d) => {
        received += d.length
        if (onProgress) onProgress(received, total)
      })
      res.pipe(out)
      out.on('finish', () => out.close(() => resolve()))
      out.on('error', reject)
      res.on('error', reject)
    })
    req.setTimeout(60_000, () => req.destroy(new Error('Download timed out')))
    req.on('error', reject)
  })
}

/** Returns the verified path of kanban-shift.exe for this package version, downloading it if needed. */
async function ensureBinary({ manifest, env = process.env, log = (m) => process.stderr.write(m) }) {
  if (env.KANBANSHIFT_BINARY) return env.KANBANSHIFT_BINARY // developer override (local build)
  if (!manifest.file || !manifest.sha256) {
    throw new Error('This is a development copy of the kanban-shift npm package (no checksums). Install a published version.')
  }
  const dir = cacheDir(manifest.version, env)
  const exe = path.join(dir, 'kanban-shift.exe')
  if (fs.existsSync(exe) && (await sha256File(exe)) === manifest.sha256) return exe

  fs.mkdirSync(dir, { recursive: true })
  const tmp = `${exe}.${process.pid}.download`
  const url = releaseUrl(manifest.version, manifest.file)
  log(`Downloading KanbanShift ${manifest.version} (one time)...\n`)
  let last = 0
  try {
    await download(url, tmp, (got, total) => {
      const pct = total ? Math.floor((got / total) * 100) : 0
      if (pct >= last + 10) {
        last = pct
        log(`  ${pct}%\n`)
      }
    })
    const actual = await sha256File(tmp)
    if (actual !== manifest.sha256) throw new Error(`Checksum mismatch for ${manifest.file}: expected ${manifest.sha256}, got ${actual}`)
    fs.renameSync(tmp, exe)
  } finally {
    fs.rmSync(tmp, { force: true })
  }
  return exe
}

module.exports = { ensureBinary, releaseUrl, cacheDir, sha256File, ALLOWED_HOSTS }
