'use strict'
// npm launcher for KanbanShift. No runtime dependencies.
// The binary is downloaded once per version from GitHub Releases and verified against the SHA-256 shipped inside
// this npm package (checksums.json is written by the release workflow), so a tampered download is rejected even if
// the release asset were replaced.

const { spawn, spawnSync } = require('node:child_process')
const crypto = require('node:crypto')
const fs = require('node:fs')
const http = require('node:http')
const https = require('node:https')
const os = require('node:os')
const path = require('node:path')
const { Transform } = require('node:stream')
const { pipeline } = require('node:stream/promises')

const REPO = 'Dattrong0512/kanban-shift'
const ALLOWED_HOSTS = new Set([
  'github.com',
  'objects.githubusercontent.com',
  'release-assets.githubusercontent.com',
])
const SUPPORTED = new Set(['win32-x64', 'darwin-arm64', 'darwin-x64'])
const NON_SERVER_COMMANDS = new Set([
  'help',
  '--help',
  '-h',
  '/?',
  '--version',
  '-v',
  'version',
  'doctor',
  'status',
  'stop',
  'update',
])

function assertSupportedPlatform(platform = process.platform, arch = process.arch) {
  if (!SUPPORTED.has(`${platform}-${arch}`)) {
    throw new Error(`KanbanShift supports Windows x64 and macOS (detected ${platform}/${arch}).`)
  }
}

function programName(platform = process.platform) {
  return platform === 'win32' ? 'kanban-shift.exe' : 'kanban-shift'
}

function isLoopbackHost(hostname) {
  return (
    hostname === '127.0.0.1' ||
    hostname === '::1' ||
    hostname === '[::1]' ||
    hostname === 'localhost'
  )
}

function validateUrl(url, allowLoopbackHttp = false) {
  const u = new URL(url)
  if (u.protocol === 'https:' && ALLOWED_HOSTS.has(u.hostname)) {
    return u
  }
  if (allowLoopbackHttp && (u.protocol === 'http:' || u.protocol === 'https:') && isLoopbackHost(u.hostname)) {
    return u
  }
  throw new Error(`Refusing to download from ${u.host}`)
}

function resolveReleaseBaseUrl(explicitBaseUrl, env = process.env) {
  const raw = explicitBaseUrl || (env && env.KANBANSHIFT_RELEASE_BASE_URL) || ''
  if (!raw) {
    return { baseUrl: null, allowLoopbackHttp: false }
  }
  const u = new URL(raw)
  const loopback = isLoopbackHost(u.hostname)
  if (loopback && (u.protocol === 'http:' || u.protocol === 'https:')) {
    return { baseUrl: raw.replace(/\/+$/, ''), allowLoopbackHttp: true }
  }
  if (u.protocol === 'https:' && ALLOWED_HOSTS.has(u.hostname)) {
    return { baseUrl: raw.replace(/\/+$/, ''), allowLoopbackHttp: false }
  }
  throw new Error(`Refusing to download from ${u.host}`)
}

function releaseUrl(version, file, baseUrl = null) {
  const encodedVersion = encodeURIComponent(version)
  const encodedFile = encodeURIComponent(file)
  if (baseUrl) {
    return `${baseUrl.replace(/\/+$/, '')}/v${encodedVersion}/${encodedFile}`
  }
  return `https://github.com/${REPO}/releases/download/v${encodedVersion}/${encodedFile}`
}

/** The same folders as AppPaths.cs uses for updates. */
function cacheDir(version, env = process.env, platform = process.platform) {
  if (platform === 'darwin') {
    return path.join(env.HOME || os.homedir(), 'Library', 'Application Support', 'KanbanShift', 'bin', version)
  }
  const base = env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local')
  return path.join(base, 'KanbanShift', 'bin', version)
}

function sha256File(file) {
  return new Promise((resolve, reject) => {
    const hash = crypto.createHash('sha256')
    fs.createReadStream(file)
      .on('error', reject)
      .on('data', (chunk) => {
        hash.update(chunk)
      })
      .on('end', () => {
        resolve(hash.digest('hex'))
      })
  })
}

function download(url, dest, onProgress, options = {}) {
  const redirects = options.redirects || 0
  const allowLoopbackHttp = Boolean(options.allowLoopbackHttp)
  const timeoutMs = options.timeoutMs || 60_000

  return new Promise((resolve, reject) => {
    let u
    try {
      u = validateUrl(url, allowLoopbackHttp)
    } catch (err) {
      reject(err)
      return
    }

    let settled = false
    let failing = false
    let activeOut = null
    let activeRes = null
    const finish = (err) => {
      if (settled) {
        return
      }
      settled = true
      if (err) {
        reject(err)
      } else {
        resolve()
      }
    }

    const failAndClose = (err) => {
      if (settled || failing) {
        return
      }
      failing = true
      const out = activeOut
      const res = activeRes
      if (res && !res.destroyed) {
        res.destroy()
      }
      if (out && !out.closed) {
        out.once('close', () => {
          finish(err)
        })
        out.destroy()
        return
      }
      finish(err)
    }

    const transport = u.protocol === 'http:' ? http : https
    const req = transport.get(u, { headers: { 'User-Agent': 'kanban-shift-npm' } }, (res) => {
      if ([301, 302, 303, 307, 308].includes(res.statusCode) && res.headers.location) {
        res.resume()
        if (redirects >= 5) {
          finish(new Error('Too many redirects'))
          return
        }
        let nextUrl
        try {
          nextUrl = new URL(res.headers.location, u).toString()
        } catch (err) {
          finish(err)
          return
        }
        download(nextUrl, dest, onProgress, {
          redirects: redirects + 1,
          allowLoopbackHttp,
          timeoutMs,
        }).then(() => finish(), finish)
        return
      }
      if (res.statusCode !== 200) {
        res.resume()
        finish(new Error(`Download failed: HTTP ${res.statusCode} for ${url}`))
        return
      }
      activeRes = res
      const total = Number(res.headers['content-length'] || 0)
      let received = 0
      const out = fs.createWriteStream(dest, { mode: 0o755 })
      activeOut = out
      const meter = new Transform({
        transform(chunk, _encoding, callback) {
          received += chunk.length
          if (onProgress) {
            onProgress(received, total)
          }
          callback(null, chunk)
        },
      })
      pipeline(res, meter, out).then(
        () => {
          if (out.closed) {
            finish(null)
            return
          }
          out.once('close', () => {
            finish(null)
          })
        },
        (err) => {
          failAndClose(err)
        },
      )
    })

    req.setTimeout(timeoutMs, () => {
      req.destroy(new Error('Download timed out'))
    })
    req.on('error', failAndClose)
  })
}

const BAR_WIDTH = 30

function formatMegabytes(bytes) {
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
}

/** One progress line: `[██████░░░░]  42%  45.1 / 108.0 MB`, or just the size when the server sends no length. */
function renderProgressBar(received, total, width = BAR_WIDTH) {
  if (!total) {
    return `  ${formatMegabytes(received)} downloaded`
  }
  const ratio = Math.min(1, received / total)
  const filled = Math.round(ratio * width)
  const pct = String(Math.floor(ratio * 100)).padStart(3)
  return `  [${'█'.repeat(filled)}${'░'.repeat(width - filled)}] ${pct}%  ${formatMegabytes(received)} / ${formatMegabytes(total)}`
}

/**
 * Download progress. In a terminal it redraws one bar in place; in a log (CI, pipes) it prints a line every 10%
 * so the output stays readable.
 */
function createProgressReporter(log, interactive, now = Date.now) {
  let lastPct = -1
  let lastDrawAt = 0
  let lastLength = 0
  let drawn = false
  let lastStep = 0

  return {
    update(received, total) {
      const pct = total ? Math.floor((Math.min(received, total) / total) * 100) : -1
      if (!interactive) {
        if (pct >= lastStep + 10) {
          lastStep = pct - (pct % 10)
          log(`  ${lastStep}%\n`)
        }
        return
      }
      const at = now()
      if (pct === lastPct && (pct !== -1 || at - lastDrawAt < 200)) {
        return
      }
      lastPct = pct
      lastDrawAt = at
      const line = renderProgressBar(received, total)
      log(`\r${line.padEnd(lastLength)}`)
      lastLength = line.length
      drawn = true
    },
    finish() {
      if (interactive && drawn) {
        log('\n')
        drawn = false
      }
    },
  }
}

function replaceFileSync(src, dest) {
  try {
    fs.renameSync(src, dest)
  } catch (err) {
    if (fs.existsSync(dest)) {
      fs.rmSync(dest, { force: true })
      fs.renameSync(src, dest)
      return
    }
    throw err
  }
}

/** Returns the verified path of the program for this package version, downloading it if needed. */
async function ensureBinary({
  manifest,
  env = process.env,
  log = (message) => process.stderr.write(message),
  interactive = Boolean(process.stderr.isTTY),
  platform = process.platform,
  arch = process.arch,
  releaseBaseUrl = null,
}) {
  assertSupportedPlatform(platform, arch)

  if (env.KANBANSHIFT_BINARY) {
    return env.KANBANSHIFT_BINARY
  }
  const asset = manifest && manifest.assets && manifest.assets[`${platform}-${arch}`]
  if (!asset || !asset.file || typeof asset.sha256 !== 'string' || !/^[0-9a-f]{64}$/i.test(asset.sha256)) {
    const version = manifest && manifest.version ? manifest.version : 'unknown'
    throw new Error(
      `This pre-release copy of kanban-shift (${version}) has no bundled release checksum yet. Install a published release from GitHub Releases or wait for the next release.`,
    )
  }

  const expected = asset.sha256.toLowerCase()
  const dir = cacheDir(manifest.version, env, platform)
  const exe = path.join(dir, programName(platform))
  if (fs.existsSync(exe) && (await sha256File(exe)) === expected) {
    return exe
  }

  const { baseUrl, allowLoopbackHttp } = resolveReleaseBaseUrl(releaseBaseUrl, env)
  fs.mkdirSync(dir, { recursive: true })
  const tmp = `${exe}.${process.pid}.${Date.now()}.download`
  const url = releaseUrl(manifest.version, asset.file, baseUrl)
  log(`Downloading KanbanShift ${manifest.version} (one time) to ${dir}\n`)
  const progress = createProgressReporter(log, interactive)
  try {
    try {
      await download(
        url,
        tmp,
        (got, total) => {
          progress.update(got, total)
        },
        { allowLoopbackHttp },
      )
    } finally {
      progress.finish()
    }
    log('Verifying the download...\n')
    const actual = (await sha256File(tmp)).toLowerCase()
    if (actual !== expected) {
      throw new Error(`Checksum mismatch for ${asset.file}: expected ${expected}, got ${actual}`)
    }
    replaceFileSync(tmp, exe)
    log('Starting KanbanShift. The first start can take a few seconds while the system scans the new file...\n')
  } finally {
    fs.rmSync(tmp, { force: true })
  }
  return exe
}

/**
 * `npx kanban-shift @latest` (with a space) passes '@latest' to the program instead of to npx.
 * Drop such tags with a hint, unless a folder of that name really exists.
 */
function dropMisplacedVersionTags(argv, cwd, log) {
  const kept = []
  for (const arg of argv) {
    const looksLikeTag = /^@[\w.-]+$/.test(arg)
    if (looksLikeTag && !fs.existsSync(path.resolve(cwd, arg))) {
      log(`Ignoring '${arg}': write the version right after the package name, without a space (npx kanban-shift${arg}).\n`)
      continue
    }
    kept.push(arg)
  }
  return kept
}

function isServerCommand(argv) {
  for (const arg of argv) {
    if (arg.toLowerCase() === '--no-browser') {
      continue
    }
    return !NON_SERVER_COMMANDS.has(arg.toLowerCase())
  }
  return true
}

function killProcessTree(pid, platform = process.platform) {
  if (!pid) {
    return
  }
  if (platform === 'win32') {
    spawnSync('taskkill', ['/PID', String(pid), '/T', '/F'], {
      stdio: 'ignore',
      windowsHide: true,
    })
    return
  }
  const { stdout } = spawnSync('pgrep', ['-P', String(pid)], { encoding: 'utf8' })
  for (const child of (stdout || '').split('\n').filter(Boolean)) {
    killProcessTree(Number(child), platform)
  }
  try {
    process.kill(pid, 'SIGKILL')
  } catch {
    // Process already exited.
  }
}

/**
 * Spawns the program and forwards Ctrl+C / SIGTERM cleanly, including when launched without an attached console.
 * Returns the child exit code.
 */
function launchBinary(exe, argv = [], options = {}) {
  const cwd = options.cwd || process.cwd()
  const env = { ...(options.env || process.env), KANBANSHIFT_LAUNCHER: 'npm' }
  const stdio = options.stdio || 'inherit'
  const windowsHide = Boolean(options.windowsHide)
  const signalTarget = options.signalTarget || process
  const graceBeforeStopMs = options.graceBeforeStopMs ?? 250
  const killTimeoutMs = options.killTimeoutMs ?? 8_000
  const stopServerOnSignal = options.stopServerOnSignal ?? isServerCommand(argv)

  return new Promise((resolve, reject) => {
    const child = spawn(exe, argv, {
      cwd,
      env,
      stdio,
      windowsHide,
    })

    if (options.onSpawn) {
      options.onSpawn(child)
    }

    let shuttingDown = false
    let stopTimer = null
    let killTimer = null
    let stopper = null

    const clearTimers = () => {
      if (stopTimer) {
        clearTimeout(stopTimer)
        stopTimer = null
      }
      if (killTimer) {
        clearTimeout(killTimer)
        killTimer = null
      }
    }

    const requestShutdown = (signal) => {
      if (shuttingDown) {
        return
      }
      shuttingDown = true
      if (child.exitCode !== null) {
        return
      }

      const sharesConsole = signal === 'SIGINT' && stdio === 'inherit' && !windowsHide
      const delayMs = sharesConsole ? graceBeforeStopMs : 0

      stopTimer = setTimeout(() => {
        if (child.exitCode !== null) {
          return
        }
        if (stopServerOnSignal) {
          stopper = spawn(exe, ['stop'], {
            cwd,
            env,
            stdio: 'ignore',
            windowsHide: true,
          })
          stopper.on('error', () => {
            killProcessTree(child.pid)
          })
        } else {
          killProcessTree(child.pid)
        }
      }, delayMs)
      stopTimer.unref()

      killTimer = setTimeout(() => {
        if (child.exitCode === null) {
          killProcessTree(child.pid)
        }
      }, delayMs + killTimeoutMs)
      killTimer.unref()
    }

    const signals = ['SIGINT', 'SIGTERM', 'SIGBREAK']
    const handlers = new Map()
    for (const sig of signals) {
      const handler = () => {
        requestShutdown(sig)
      }
      handlers.set(sig, handler)
      signalTarget.on(sig, handler)
    }

    const cleanup = () => {
      clearTimers()
      for (const [sig, handler] of handlers) {
        signalTarget.removeListener(sig, handler)
      }
    }

    const waitForStopper = () => {
      if (!stopper || stopper.exitCode !== null) {
        return Promise.resolve()
      }
      return new Promise((done) => {
        const timer = setTimeout(() => {
          if (stopper && stopper.exitCode === null) {
            killProcessTree(stopper.pid)
          }
          done()
        }, 3000)
        timer.unref()
        stopper.once('exit', () => {
          clearTimeout(timer)
          done()
        })
      })
    }

    child.on('error', (err) => {
      cleanup()
      reject(err)
    })

    child.on('exit', (code) => {
      cleanup()
      waitForStopper().then(() => {
        if (code === null) {
          resolve(shuttingDown ? 0 : 1)
          return
        }
        resolve(code)
      })
    })
  })
}

async function run(options) {
  const log = options.log || ((message) => process.stderr.write(message))
  const argv = dropMisplacedVersionTags(options.argv || [], options.cwd || process.cwd(), log)
  const exe = await ensureBinary({ ...options, log })
  return launchBinary(exe, argv, options)
}

module.exports = {
  ALLOWED_HOSTS,
  assertSupportedPlatform,
  cacheDir,
  createProgressReporter,
  download,
  dropMisplacedVersionTags,
  ensureBinary,
  isServerCommand,
  killProcessTree,
  launchBinary,
  releaseUrl,
  renderProgressBar,
  run,
  sha256File,
}
