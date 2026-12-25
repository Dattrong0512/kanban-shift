'use strict'

const assert = require('node:assert/strict')
const { execFile, execFileSync, spawn } = require('node:child_process')
const crypto = require('node:crypto')
const { EventEmitter } = require('node:events')
const fs = require('node:fs')
const http = require('node:http')
const os = require('node:os')
const path = require('node:path')
const test = require('node:test')
const { promisify } = require('node:util')

const execFileAsync = promisify(execFile)

const {
  assertSupportedPlatform,
  cacheDir,
  createProgressReporter,
  dropMisplacedVersionTags,
  ensureBinary,
  isServerCommand,
  killProcessTree,
  launchBinary,
  releaseUrl,
  renderProgressBar,
  run,
  sha256File,
} = require('../lib/launcher')

test('renderProgressBar draws a fixed-width bar with percent and sizes, or the size alone without a length', () => {
  const mb = 1024 * 1024
  assert.equal(renderProgressBar(0, 100 * mb, 10), `  [${'░'.repeat(10)}]   0%  0.0 MB / 100.0 MB`)
  assert.equal(renderProgressBar(42 * mb, 100 * mb, 10), `  [${'█'.repeat(4)}${'░'.repeat(6)}]  42%  42.0 MB / 100.0 MB`)
  assert.equal(renderProgressBar(100 * mb, 100 * mb, 10), `  [${'█'.repeat(10)}] 100%  100.0 MB / 100.0 MB`)
  assert.equal(renderProgressBar(5 * mb, 0), '  5.0 MB downloaded')
})

test('progress redraws one line in a terminal and ends it with a newline', () => {
  const out = []
  const progress = createProgressReporter((m) => out.push(m), true)
  for (let got = 0; got <= 1000; got += 5) {
    progress.update(got, 1000)
  }
  progress.finish()

  const draws = out.filter((m) => m.startsWith('\r'))
  assert.equal(draws.length, 101, 'one redraw per percent, not one per chunk')
  assert.ok(draws.every((m) => !m.includes('\n')), 'the bar stays on one line')
  assert.ok(draws.at(-1).includes('100%'))
  assert.equal(out.at(-1), '\n')
})

test('progress prints a line every 10% when the output is not a terminal', () => {
  const out = []
  const progress = createProgressReporter((m) => out.push(m), false)
  for (let got = 0; got <= 1000; got += 7) {
    progress.update(got, 1000)
  }
  progress.update(1000, 1000)
  progress.finish()

  assert.deepEqual(out, ['  10%\n', '  20%\n', '  30%\n', '  40%\n', '  50%\n', '  60%\n', '  70%\n', '  80%\n', '  90%\n', '  100%\n'])
})

test('a version tag typed after a space is dropped with a hint, unless such a folder exists', () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-tag-'))
  try {
    fs.mkdirSync(path.join(root, '@team'))
    const logs = []
    const argv = dropMisplacedVersionTags(['@latest', '.', '@team', '--no-browser'], root, (m) => logs.push(m))

    assert.deepEqual(argv, ['.', '@team', '--no-browser'])
    assert.equal(logs.length, 1)
    assert.match(logs[0], /Ignoring '@latest'.*npx kanban-shift@latest/)
  } finally {
    fs.rmSync(root, { recursive: true, force: true })
  }
})

function isProcessAlive(pid) {
  try {
    process.kill(pid, 0)
    return true
  } catch {
    return false
  }
}

async function waitForDead(pid, timeoutMs = 5000) {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    if (!isProcessAlive(pid)) {
      return true
    }
    await new Promise((resolve) => setTimeout(resolve, 50))
  }
  return !isProcessAlive(pid)
}

async function withTimeout(promise, timeoutMs, message) {
  let timer = null
  const timeout = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new Error(message)), timeoutMs)
  })
  try {
    return await Promise.race([promise, timeout])
  } finally {
    if (timer) {
      clearTimeout(timer)
    }
  }
}

async function startFakeReleaseServer(handler) {
  const server = http.createServer(handler)
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve))
  const address = server.address()
  return {
    server,
    baseUrl: `http://127.0.0.1:${address.port}`,
    close: () =>
      new Promise((resolve) => {
        server.close(resolve)
        if (typeof server.closeAllConnections === 'function') {
          server.closeAllConnections()
        }
      }),
  }
}

function findSingleFileExe() {
  if (process.env.KANBANSHIFT_E2E_EXE && fs.existsSync(process.env.KANBANSHIFT_E2E_EXE)) {
    return path.resolve(process.env.KANBANSHIFT_E2E_EXE)
  }

  const repoRoot = path.resolve(__dirname, '..', '..', '..')
  const candidates = []
  const distDir = path.join(repoRoot, '.artifacts', 'dist')
  if (fs.existsSync(distDir)) {
    for (const entry of fs.readdirSync(distDir)) {
      if (process.platform === 'win32' ? /^kanban-shift-.*-win-x64\.exe$/i.test(entry) : entry.endsWith(`-osx-${process.arch}`)) {
        candidates.push(path.join(distDir, entry))
      }
    }
  }
  candidates.push(path.join(repoRoot, '.artifacts', 'publish', process.platform === 'win32' ? 'kanban-shift.exe' : 'kanban-shift'))

  for (const file of candidates) {
    if (fs.existsSync(file)) {
      return file
    }
  }
  return null
}

test('release URL points at the tagged GitHub release asset', () => {
  assert.equal(
    releaseUrl('0.2.0', 'kanban-shift-0.2.0-win-x64.exe'),
    'https://github.com/Dattrong0512/kanban-shift/releases/download/v0.2.0/kanban-shift-0.2.0-win-x64.exe',
  )
})

test('binaries are cached per version in the data folder of the system', () => {
  assert.equal(
    cacheDir('1.0.0', { LOCALAPPDATA: 'C:\\L' }, 'win32'),
    path.join('C:\\L', 'KanbanShift', 'bin', '1.0.0'),
  )
  assert.equal(
    cacheDir('1.0.0', { HOME: '/Users/me' }, 'darwin'),
    path.join('/Users/me', 'Library', 'Application Support', 'KanbanShift', 'bin', '1.0.0'),
  )
})

test('a Mac gets the asset for its processor under the name kanban-shift', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-mac-'))
  try {
    const dir = cacheDir('9.9.9', { HOME: root }, 'darwin')
    fs.mkdirSync(dir, { recursive: true })
    fs.writeFileSync(path.join(dir, 'kanban-shift'), 'mac-binary')
    const sha256 = crypto.createHash('sha256').update('mac-binary').digest('hex')
    const got = await ensureBinary({
      manifest: { version: '9.9.9', assets: { 'darwin-arm64': { file: 'kanban-shift-9.9.9-osx-arm64', sha256 }, 'win32-x64': { file: 'x.exe', sha256: '0'.repeat(64) } } },
      env: { HOME: root },
      log: () => {},
      platform: 'darwin',
      arch: 'arm64',
    })
    assert.equal(got, path.join(dir, 'kanban-shift'))
  } finally {
    fs.rmSync(root, { recursive: true, force: true })
  }
})

test('a cached binary with the right hash is used without downloading', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-'))
  try {
    const dir = cacheDir('9.9.9', { LOCALAPPDATA: root }, 'win32')
    fs.mkdirSync(dir, { recursive: true })
    const exe = path.join(dir, 'kanban-shift.exe')
    fs.writeFileSync(exe, 'fake-binary')
    const sha256 = crypto.createHash('sha256').update('fake-binary').digest('hex')
    assert.equal(await sha256File(exe), sha256)
    const got = await ensureBinary({
      manifest: { version: '9.9.9', assets: { 'win32-x64': { file: 'x.exe', sha256 } } },
      env: { LOCALAPPDATA: root },
      log: () => {},
      platform: 'win32',
      arch: 'x64',
    })
    assert.equal(got, exe)
  } finally {
    fs.rmSync(root, { recursive: true, force: true })
  }
})

test('pre-release copies without checksums refuse to run with a clear message', async () => {
  await assert.rejects(
    ensureBinary({
      manifest: { version: '0.1.0-alpha.0', assets: {} },
      env: {},
      log: () => {},
      platform: 'win32',
      arch: 'x64',
    }),
    /no bundled release checksum/i,
  )
})

test('KANBANSHIFT_BINARY overrides for local builds on Windows x64', async () => {
  const got = await ensureBinary({
    manifest: { version: '0.1.0-alpha.0' },
    env: { KANBANSHIFT_BINARY: 'C:\\dev\\kanban-shift.exe' },
    log: () => {},
    platform: 'win32',
    arch: 'x64',
  })
  assert.equal(got, 'C:\\dev\\kanban-shift.exe')
})

test('rejects other platforms with a clear message', async () => {
  for (const [platform, arch] of [
    ['linux', 'x64'],
    ['win32', 'arm64'],
    ['win32', 'ia32'],
  ]) {
    assert.throws(
      () => assertSupportedPlatform(platform, arch),
      new RegExp(`Windows x64 and macOS.*${platform}/${arch}`),
    )
    await assert.rejects(
      ensureBinary({
        manifest: { version: '0.1.0', assets: { 'win32-x64': { file: 'x.exe', sha256: 'a'.repeat(64) } } },
        env: {},
        log: () => {},
        platform,
        arch,
      }),
      /Windows x64 and macOS/,
    )
  }
})

test('downloads asset from local fake release server with redirect, verifies SHA-256, and caches', async () => {
  const payload = Buffer.from('kanban-shift-fake-release-payload-v1')
  const sha256 = crypto.createHash('sha256').update(payload).digest('hex')
  const file = 'kanban-shift-0.1.0-rc.1-win-x64.exe'
  let assetHits = 0

  const fake = await startFakeReleaseServer((req, res) => {
    if (req.url === `/v0.1.0-rc.1/${file}`) {
      res.writeHead(302, { Location: `/assets/${file}` })
      res.end()
      return
    }
    if (req.url === `/assets/${file}`) {
      assetHits += 1
      res.writeHead(200, { 'Content-Length': String(payload.length) })
      res.end(payload)
      return
    }
    res.writeHead(404)
    res.end('not found')
  })

  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-dl-'))
  try {
    const manifest = { version: '0.1.0-rc.1', assets: { 'win32-x64': { file, sha256 } } }
    const logs = []
    const exe = await ensureBinary({
      manifest,
      env: { LOCALAPPDATA: root },
      log: (m) => logs.push(m),
      platform: 'win32',
      arch: 'x64',
      releaseBaseUrl: fake.baseUrl,
    })

    assert.equal(assetHits, 1)
    assert.equal(await sha256File(exe), sha256)
    assert.ok(logs.some((line) => line.includes('Downloading KanbanShift 0.1.0-rc.1')))
    assert.ok(logs.some((line) => line.includes(path.dirname(exe))), 'tells the user where the exe is kept')
    const verifying = logs.findIndex((line) => line.startsWith('Verifying the download'))
    const starting = logs.findIndex((line) => line.startsWith('Starting KanbanShift'))
    assert.ok(verifying > 0 && starting > verifying, 'reports the steps after the download so it never looks frozen')

    // Second invocation must reuse the verified cached binary without hitting the server again.
    const cached = await ensureBinary({
      manifest,
      env: { LOCALAPPDATA: root },
      log: () => {},
      platform: 'win32',
      arch: 'x64',
      releaseBaseUrl: fake.baseUrl,
    })
    assert.equal(cached, exe)
    assert.equal(assetHits, 1)
  } finally {
    await fake.close()
    fs.rmSync(root, { recursive: true, force: true })
  }
})

test('rejects tampered download with bad SHA-256 and leaves no corrupt binary in cache', async () => {
  const expectedPayload = Buffer.from('legitimate-binary')
  const expectedSha = crypto.createHash('sha256').update(expectedPayload).digest('hex')
  const tamperedPayload = Buffer.from('tampered-binary-bytes')
  const file = 'kanban-shift-0.1.0-rc.1-win-x64.exe'

  const fake = await startFakeReleaseServer((req, res) => {
    if (req.url === `/v0.1.0-rc.1/${file}`) {
      res.writeHead(200, { 'Content-Length': String(tamperedPayload.length) })
      res.end(tamperedPayload)
      return
    }
    res.writeHead(404)
    res.end()
  })

  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-bad-'))
  try {
    await assert.rejects(
      ensureBinary({
        manifest: { version: '0.1.0-rc.1', assets: { 'win32-x64': { file, sha256: expectedSha } } },
        env: { LOCALAPPDATA: root },
        log: () => {},
        platform: 'win32',
        arch: 'x64',
        releaseBaseUrl: fake.baseUrl,
      }),
      /Checksum mismatch/,
    )

    const dir = cacheDir('0.1.0-rc.1', { LOCALAPPDATA: root }, 'win32')
    const leftovers = fs.existsSync(dir) ? fs.readdirSync(dir) : []
    assert.deepEqual(leftovers, [])
  } finally {
    await fake.close()
    fs.rmSync(root, { recursive: true, force: true })
  }
})

test('rejects untrusted hosts and redirects to untrusted hosts', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-host-'))
  const file = 'kanban-shift-0.1.0-rc.1-win-x64.exe'
  const sha256 = 'a'.repeat(64)

  const redirector = await startFakeReleaseServer((req, res) => {
    res.writeHead(302, { Location: 'https://evil.example/payload.exe' })
    res.end()
  })

  try {
    await assert.rejects(
      ensureBinary({
        manifest: { version: '0.1.0-rc.1', assets: { 'win32-x64': { file, sha256 } } },
        env: { LOCALAPPDATA: root },
        log: () => {},
        platform: 'win32',
        arch: 'x64',
        releaseBaseUrl: 'http://evil.example/releases',
      }),
      /Refusing to download from evil\.example/,
    )

    await assert.rejects(
      ensureBinary({
        manifest: { version: '0.1.0-rc.1', assets: { 'win32-x64': { file, sha256 } } },
        env: { LOCALAPPDATA: root },
        log: () => {},
        platform: 'win32',
        arch: 'x64',
        releaseBaseUrl: redirector.baseUrl,
      }),
      /Refusing to download from evil\.example/,
    )
  } finally {
    await redirector.close()
    fs.rmSync(root, { recursive: true, force: true })
  }
})

test('rejects malformed redirect Location headers cleanly without uncaught exceptions (F-26)', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-bad-redir-'))
  const file = 'kanban-shift-0.1.0-rc.1-win-x64.exe'
  const sha256 = 'a'.repeat(64)

  const redirector = await startFakeReleaseServer((req, res) => {
    res.writeHead(302, { Location: 'http://[invalid' })
    res.end()
  })

  try {
    await assert.rejects(
      ensureBinary({
        manifest: { version: '0.1.0-rc.1', assets: { 'win32-x64': { file, sha256 } } },
        env: { LOCALAPPDATA: root },
        log: () => {},
        platform: 'win32',
        arch: 'x64',
        releaseBaseUrl: redirector.baseUrl,
      }),
      /Invalid URL/,
    )

    const dir = cacheDir('0.1.0-rc.1', { LOCALAPPDATA: root }, 'win32')
    const leftovers = fs.existsSync(dir) ? fs.readdirSync(dir) : []
    assert.deepEqual(leftovers, [])
  } finally {
    await redirector.close()
    fs.rmSync(root, { recursive: true, force: true })
  }
})

test('closes destination stream and removes temp file cleanly when server aborts mid-download (R2-22)', async () => {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-abort-'))
  const file = 'kanban-shift-0.1.0-rc.1-win-x64.exe'
  const sha256 = 'a'.repeat(64)

  const aborter = await startFakeReleaseServer((req, res) => {
    if (req.url === `/v0.1.0-rc.1/${file}`) {
      res.writeHead(200, { 'Content-Length': '65536' })
      res.write(Buffer.alloc(4096, 0x41), () => {
        setTimeout(() => {
          req.socket.destroy()
        }, 10)
      })
      return
    }
    res.writeHead(404)
    res.end()
  })

  try {
    await assert.rejects(
      ensureBinary({
        manifest: { version: '0.1.0-rc.1', assets: { 'win32-x64': { file, sha256 } } },
        env: { LOCALAPPDATA: root },
        log: () => {},
        platform: 'win32',
        arch: 'x64',
        releaseBaseUrl: aborter.baseUrl,
      }),
      (err) => {
        assert.ok(err instanceof Error)
        assert.notEqual(err.code, 'EBUSY')
        assert.notEqual(err.code, 'EPERM')
        return true
      },
    )

    const dir = cacheDir('0.1.0-rc.1', { LOCALAPPDATA: root }, 'win32')
    const leftovers = fs.existsSync(dir) ? fs.readdirSync(dir) : []
    assert.deepEqual(leftovers, [])
  } finally {
    await aborter.close()
    fs.rmSync(root, { recursive: true, force: true })
  }
})

test('classifies server launches versus one-shot subcommands', () => {
  assert.equal(isServerCommand([]), true)
  assert.equal(isServerCommand(['.']), true)
  assert.equal(isServerCommand(['.', '--no-browser']), true)
  assert.equal(isServerCommand(['--no-browser', 'C:\\repo']), true)
  assert.equal(isServerCommand(['doctor']), false)
  assert.equal(isServerCommand(['status']), false)
  assert.equal(isServerCommand(['stop']), false)
  assert.equal(isServerCommand(['--version']), false)
  assert.equal(isServerCommand(['--help']), false)
})

test('console-less Ctrl+C (SIGINT) terminates child and grandchild with zero orphans', async () => {
  const helperScript = [
    'const { spawn } = require("node:child_process");',
    'const grand = spawn(process.execPath, ["-e", "setInterval(() => {}, 60000)"], { stdio: "ignore", windowsHide: true });',
    'process.stdout.write(`PIDS ${process.pid} ${grand.pid}\\n`);',
    'setInterval(() => {}, 60000);',
  ].join(' ')

  const signalTarget = new EventEmitter()
  let childPid = null
  let grandPid = null
  let stdout = ''
  let readyResolve
  const ready = new Promise((resolve) => {
    readyResolve = resolve
  })

  const runPromise = launchBinary(process.execPath, ['-e', helperScript], {
    stdio: ['ignore', 'pipe', 'pipe'],
    windowsHide: true,
    signalTarget,
    stopServerOnSignal: false,
    onSpawn: (child) => {
      child.stdout.on('data', (chunk) => {
        stdout += chunk.toString('utf8')
        const match = stdout.match(/PIDS (\d+) (\d+)/)
        if (match) {
          childPid = Number(match[1])
          grandPid = Number(match[2])
          readyResolve()
        }
      })
    },
  })

  await withTimeout(ready, 5000, 'helper did not print PIDs')

  assert.ok(isProcessAlive(childPid), 'child should be alive before SIGINT')
  assert.ok(isProcessAlive(grandPid), 'grandchild should be alive before SIGINT')

  signalTarget.emit('SIGINT')
  await runPromise

  assert.equal(await waitForDead(childPid), true, `child PID ${childPid} still alive`)
  assert.equal(await waitForDead(grandPid), true, `grandchild PID ${grandPid} still alive (orphan)`)
})

test('bin/kanban-shift.js forwards arguments, repo cwd, and KANBANSHIFT_LAUNCHER=npm', async () => {
  const work = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-bin-'))
  const repoDir = path.join(work, 'sample-repo')
  fs.mkdirSync(repoDir, { recursive: true })
  const binScript = path.resolve(__dirname, '..', 'bin', 'kanban-shift.js')

  try {
    // Use node.exe as KANBANSHIFT_BINARY to verify exact argument, cwd, and env forwarding through bin/kanban-shift.js.
    const probe = 'console.log(JSON.stringify({ cwd: process.cwd(), argv: process.argv.slice(1), launcher: process.env.KANBANSHIFT_LAUNCHER }))'
    const output = execFileSync(process.execPath, [binScript, '-e', probe, '.'], {
      cwd: repoDir,
      env: { ...process.env, KANBANSHIFT_BINARY: process.execPath },
      encoding: 'utf8',
      windowsHide: true,
    })

    const parsed = JSON.parse(output.trim())
    // The temporary folder of macOS is behind a link.
    assert.equal(parsed.cwd.toLowerCase(), fs.realpathSync(repoDir).toLowerCase())
    assert.deepEqual(parsed.argv, ['.'])
    assert.equal(parsed.launcher, 'npm')
  } finally {
    fs.rmSync(work, { recursive: true, force: true })
  }
})

test('end-to-end against the real single-file program via local fake release server (download, verify, repo dot, console-less Ctrl+C)', async (t) => {
  const realExe = findSingleFileExe()
  if (!realExe) {
    t.skip('No published single-file program found (set KANBANSHIFT_E2E_EXE or run dotnet publish).')
    return
  }

  const version = '0.1.0-rc.1'
  const target = `${process.platform}-${process.arch}`
  const file = process.platform === 'win32' ? `kanban-shift-${version}-win-x64.exe` : `kanban-shift-${version}-osx-${process.arch}`
  const sha256 = await sha256File(realExe)
  const stat = fs.statSync(realExe)
  let downloadCount = 0

  const fake = await startFakeReleaseServer((req, res) => {
    if (req.url === `/v${version}/${file}`) {
      res.writeHead(302, { Location: `/assets/${file}` })
      res.end()
      return
    }
    if (req.url === `/assets/${file}`) {
      downloadCount += 1
      res.writeHead(200, { 'Content-Length': String(stat.size) })
      fs.createReadStream(realExe).pipe(res)
      return
    }
    res.writeHead(404)
    res.end()
  })

  const work = fs.mkdtempSync(path.join(os.tmpdir(), 'ks-npm-e2e-'))
  const localAppData = path.join(work, 'localappdata')
  const ksHome = path.join(work, 'home')
  const extractDir = path.join(work, 'extract')
  const repoDir = path.join(work, 'repo')
  const pkgDir = path.join(work, 'pkg')
  const instance = `npm-e2e-${crypto.randomBytes(4).toString('hex')}`

  fs.mkdirSync(localAppData, { recursive: true })
  fs.mkdirSync(ksHome, { recursive: true })
  fs.mkdirSync(extractDir, { recursive: true })
  fs.mkdirSync(repoDir, { recursive: true })
  fs.mkdirSync(path.join(pkgDir, 'bin'), { recursive: true })
  fs.mkdirSync(path.join(pkgDir, 'lib'), { recursive: true })

  // Stage an unpacked copy of the npm package with checksums.json pointing at our fake release server asset.
  const srcRoot = path.resolve(__dirname, '..')
  fs.copyFileSync(path.join(srcRoot, 'bin', 'kanban-shift.js'), path.join(pkgDir, 'bin', 'kanban-shift.js'))
  fs.copyFileSync(path.join(srcRoot, 'lib', 'launcher.js'), path.join(pkgDir, 'lib', 'launcher.js'))
  fs.writeFileSync(
    path.join(pkgDir, 'checksums.json'),
    JSON.stringify({ version, assets: { [target]: { file, sha256 } } }, null, 2),
  )

  execFileSync('git', ['init'], { cwd: repoDir, stdio: 'ignore', windowsHide: true })

  const env = {
    ...process.env,
    LOCALAPPDATA: localAppData,
    HOME: localAppData,
    KANBANSHIFT_HOME: ksHome,
    KANBANSHIFT_INSTANCE: instance,
    DOTNET_BUNDLE_EXTRACT_BASE_DIR: extractDir,
    KANBANSHIFT_RELEASE_BASE_URL: fake.baseUrl,
  }
  delete env.KANBANSHIFT_BINARY

  let serverPid = null
  try {
    // 1. Run bin/kanban-shift.js --version: downloads from fake release server, verifies SHA-256, runs exe.
    const binPath = path.join(pkgDir, 'bin', 'kanban-shift.js')
    const { stdout: versionOut } = await execFileAsync(process.execPath, [binPath, '--version'], {
      cwd: repoDir,
      env,
      encoding: 'utf8',
      windowsHide: true,
    })
    assert.ok(versionOut.trim().length > 0, 'expected non-empty --version output')
    assert.equal(downloadCount, 1, 'should download once from fake release server')

    // 2. Launch `kanban-shift . --no-browser` console-less and verify it listens, reports status, and stops cleanly on Ctrl+C (SIGINT).
    const manifest = { version, assets: { [target]: { file, sha256 } } }
    const signalTarget = new EventEmitter()
    let out = ''
    let listeningResolve
    const listening = new Promise((resolve) => {
      listeningResolve = resolve
    })

    const runPromise = run({
      argv: ['.', '--no-browser'],
      manifest,
      cwd: repoDir,
      env,
      log: () => {},
      stdio: ['ignore', 'pipe', 'pipe'],
      windowsHide: true,
      signalTarget,
      onSpawn: (child) => {
        serverPid = child.pid
        child.stdout.on('data', (chunk) => {
          out += chunk.toString('utf8')
          if (/listening on http:\/\/127\.0\.0\.1:\d+/.test(out)) {
            listeningResolve()
          }
        })
      },
    })

    await withTimeout(listening, 30_000, `server did not listen; output: ${out}`)

    assert.equal(downloadCount, 1, 'cached binary must be reused without re-downloading')
    assert.ok(isProcessAlive(serverPid), 'kanban-shift.exe should be running')

    // Check `status` through bin/kanban-shift.js while running.
    const { stdout: statusOut } = await execFileAsync(process.execPath, [binPath, 'status'], {
      cwd: repoDir,
      env,
      encoding: 'utf8',
      windowsHide: true,
    })
    assert.match(statusOut, new RegExp(`PID:\\s+${serverPid}`))

    // Simulate Ctrl+C (SIGINT) in console-less mode: launcher sends `stop` over the named pipe and exits 0 with zero orphans.
    signalTarget.emit('SIGINT')
    const exitCode = await runPromise
    assert.equal(exitCode, 0)
    assert.equal(await waitForDead(serverPid, 10_000), true, `kanban-shift.exe PID ${serverPid} survived shutdown`)
  } finally {
    if (serverPid && isProcessAlive(serverPid)) {
      killProcessTree(serverPid)
    }
    await fake.close()
    fs.rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 })
  }
})
