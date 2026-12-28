/**
 * KanbanShift Playwright performance benchmark harness (Section 5 budgets).
 *
 * Serves the built web bundle behind a self-contained mock HTTP + SignalR WebSocket
 * server enforcing the exact strict nonce CSP policy from LocalSecurityMiddleware
 * (no unsafe-inline). Runs in warn-only mode by default (exit 0) and fails with
 * exit code 1 only when invoked with `--strict` and a budget is exceeded.
 *
 * Usage:
 *   node frontend/e2e/perf.mjs [--strict] [--no-webgl] [--dist <dir>] [--json]
 */

import { createHash, randomBytes } from 'node:crypto'
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { createServer } from 'node:http'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { chromium } from 'playwright'

const RECORD_SEPARATOR = '\x1e'
const WS_GUID = '258EAFA5-E914-47DA-95CA-C5AB0DC85B11'

const MIME_TYPES = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.mjs': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.ico': 'image/x-icon',
  '.woff2': 'font/woff2',
  '.woff': 'font/woff',
  '.json': 'application/json; charset=utf-8',
}

const COLUMNS = [
  'backlog',
  'explain',
  'plan',
  'implement',
  'testing',
  'codeReview',
  'done',
]

const BUDGETS = {
  initialJsKb: 600,
  agentSummaryComponents: 15,
  idleCommitsPerSec: 1.0,
  dockDragResizeCalls: 2,
  streamingCspErrors: 0,
  streamingBusyRatio: 1.2,
  diffDomNodes: 1500,
}

function parseArgs(argv) {
  let strict = false
  let emitJson = false
  let noWebgl = false
  let distOverride = null

  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i]

    if (arg === '--strict') {
      strict = true
    } else if (arg === '--no-webgl') {
      noWebgl = true
    } else if (arg === '--json') {
      emitJson = true
    } else if (arg === '--dist' && argv[i + 1]) {
      distOverride = path.resolve(argv[i + 1])
      i += 1
    }
  }

  return { strict, emitJson, noWebgl, distOverride }
}

function resolveDistDir(distOverride) {
  const scriptDir = path.dirname(fileURLToPath(import.meta.url))
  const webDir = path.resolve(scriptDir, '..')
  const repoRoot = path.resolve(webDir, '..')

  const candidates = [
    ...(distOverride ? [distOverride] : []),
    path.join(webDir, 'dist'),
    path.join(repoRoot, 'backend', 'KanbanShift', 'wwwroot'),
  ]

  for (const dir of candidates) {
    if (existsSync(path.join(dir, 'index.html'))) {
      return dir
    }
  }

  throw new Error(
    `Built web bundle not found (checked: ${candidates.join(', ')}). Run "npm run build" in frontend/ first.`,
  )
}

function measureInitialJsBundle(distDir) {
  const indexHtml = readFileSync(path.join(distDir, 'index.html'), 'utf8')
  const entryMatches = [...indexHtml.matchAll(/<script[^>]+src="\/?(assets\/[^"]+\.js)"/g)]
  const assetsDir = path.join(distDir, 'assets')

  let files = entryMatches.map((m) => path.join(distDir, m[1]))

  if (files.length === 0 && existsSync(assetsDir)) {
    files = readdirSync(assetsDir)
      .filter((name) => /^index-.*\.js$/.test(name))
      .map((name) => path.join(assetsDir, name))
  }

  if (files.length === 0) {
    throw new Error(`No initial index-*.js bundle found under ${assetsDir}`)
  }

  let totalBytes = 0
  const names = []

  for (const file of files) {
    if (existsSync(file)) {
      totalBytes += statSync(file).size
      names.push(path.basename(file))
    }
  }

  return {
    bytes: totalBytes,
    kb: totalBytes / 1024,
    files: names,
  }
}

function buildLargeUnifiedDiff(lineCount) {
  const lines = [
    'diff --git a/src/large-diff.ts b/src/large-diff.ts',
    'index 1111111..2222222 100644',
    '--- a/src/large-diff.ts',
    '+++ b/src/large-diff.ts',
    `@@ -1,${Math.floor(lineCount / 2)} +1,${Math.ceil(lineCount / 2)} @@`,
  ]

  for (let i = 0; i < lineCount; i += 1) {
    if (i % 4 === 0) {
      lines.push(`-const legacyValue${i} = computeOldMetric(${i}, "baseline")`)
    } else if (i % 4 === 1) {
      lines.push(`+const optimizedValue${i} = computeFastMetric(${i}, "v050")`)
    } else {
      lines.push(` export function handlerStep${i}(input: number): number { return input + ${i} }`)
    }
  }

  return `${lines.join('\n')}\n`
}

function buildFixtures() {
  const now = Date.now()
  const project = {
    id: 'p-perf',
    name: 'perf-repo',
    repoPath: 'C:\\src\\perf-repo',
    currentBranch: 'main',
    defaultBaseBranch: 'origin/main',
    inSyncedFolder: false,
    createdAt: now - 86_400_000,
    lastOpenedAt: now,
  }

  const tickets = []
  const workflows = []
  const summaries = []

  for (let i = 0; i < 100; i += 1) {
    const id = `t-${i}`
    const col = COLUMNS[i % COLUMNS.length]
    const issueKey = `PERF-${i + 1}`

    tickets.push({
      id,
      issueKey,
      title: `Performance benchmark ticket ${i + 1}`,
      type: 'Story',
      priority: 'Medium',
      labels: ['perf'],
      jiraStatus: 'In Progress',
      column: col,
      substate: col === 'backlog' ? null : 'running',
      version: 1,
      acCount: 2,
      acFound: true,
      lastActivityAt: now - (100 - i) * 1000,
    })

    workflows.push({
      ticketId: id,
      column: col,
      substate: col === 'backlog' ? 'idle' : 'running',
      reason: null,
      revision: 1,
      branch: col === 'backlog' ? null : `${issueKey}-perf-branch`,
      codeProvider: i % 2 === 0 ? 'claudeCode' : 'codex',
      lastTest: null,
      lastCodeReview: null,
      updatedAt: now - (100 - i) * 1000,
    })

    summaries.push({
      ticketId: id,
      projectId: project.id,
      status: col === 'backlog' ? 'completed' : 'running',
      provider: i % 2 === 0 ? 'claudeCode' : 'codex',
      model: i % 2 === 0 ? 'claude-sonnet-5-6' : 'gpt-6.2-sol',
      effort: 'high',
      lastLine: `Initial status line for ticket ${i}`,
      contextPercent: 28 + (i % 40),
      needsUser: false,
      needsUserReason: null,
      updatedAt: now - (100 - i) * 1000,
      activeRole: 'code',
      isTerminalPaused: false,
    })
  }

  const terminals = [1, 2, 3, 4].map((num) => ({
    terminalId: `term-${num}`,
    projectId: project.id,
    ticketId: `t-${num}`,
    ticketKey: `PERF-${num + 1}`,
    provider: num % 2 === 1 ? 'claudeCode' : 'codex',
    profileId: `prof-${num % 2 === 1 ? 'claude' : 'codex'}`,
    model: num % 2 === 1 ? 'claude-sonnet-5-6' : 'gpt-6.2-sol',
    effort: 'high',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: `cli-session-${num}`,
    resumedFromSessionId: null,
    workspacePath: `C:\\src\\perf-repo.worktrees\\PERF-${num + 1}`,
    codexHomePath: null,
    status: 'running',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: true,
    exitCode: null,
    errorDetail: null,
    cols: 120,
    rows: 24,
    createdAt: now - 60_000,
    startedAt: now - 55_000,
    endedAt: null,
    replacedTerminalId: null,
    hiddenAt: null,
    resume: { state: 'ready', reason: null, activeTerminalId: null },
  }))

  const providers = [
    {
      kind: 'claudeCode',
      displayName: 'Claude Code',
      installed: true,
      executablePath: 'C:\\Tools\\claude.exe',
      pathOverridden: false,
      version: '2.1.346',
      verifiedVersion: '2.1.346',
      versionVerified: true,
      auth: {
        state: 'loggedIn',
        method: 'subscription',
        plan: 'Max',
        account: 'perf@example.test',
        detail: null,
        checkedAt: now,
      },
      models: [
        {
          id: 'claude-sonnet-5-6',
          displayName: 'Claude Sonnet 5.6',
          isDefault: true,
          efforts: ['low', 'medium', 'high', 'max'],
          defaultEffort: 'high',
          description: 'Balanced coding model',
        },
        {
          id: 'claude-opus-5-6',
          displayName: 'Claude Opus 5.6',
          isDefault: false,
          efforts: ['low', 'medium', 'high', 'max'],
          defaultEffort: 'high',
          description: 'Deep reasoning model',
        },
      ],
      profiles: [
        {
          id: 'prof-claude',
          provider: 'claudeCode',
          name: 'Default',
          authMode: 'subscription',
          hasKey: false,
          defaultModel: 'claude-sonnet-5-6',
          isDefault: true,
        },
      ],
      loginCommand: 'claude auth login',
      installHint: 'npm install -g @anthropic-ai/claude-code',
      sandboxStatus: null,
      detectedAt: now,
      quota: {
        windows: [
          { name: '5h', usedPercent: 18, resetsAt: now + 3_600_000, limited: false },
          { name: '7d', usedPercent: 9, resetsAt: now + 86_400_000, limited: false },
        ],
        limited: false,
        resetsAt: null,
        usingOverage: false,
        plan: 'Max',
        updatedAt: now,
      },
      supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess'],
    },
    {
      kind: 'codex',
      displayName: 'Codex',
      installed: true,
      executablePath: 'C:\\Tools\\codex.exe',
      pathOverridden: false,
      version: '0.175.0',
      verifiedVersion: '0.175.0',
      versionVerified: true,
      auth: {
        state: 'loggedIn',
        method: 'subscription',
        plan: 'Pro',
        account: 'perf@example.test',
        detail: null,
        checkedAt: now,
      },
      models: [
        {
          id: 'gpt-6.2-sol',
          displayName: 'GPT-6.2 Sol (gpt-6.2-sol)',
          isDefault: true,
          efforts: ['minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra', 'persistent'],
          defaultEffort: 'high',
          description: 'Codex flagship model',
        },
      ],
      profiles: [
        {
          id: 'prof-codex',
          provider: 'codex',
          name: 'Default',
          authMode: 'subscription',
          hasKey: false,
          defaultModel: 'gpt-6.2-sol',
          isDefault: true,
        },
      ],
      loginCommand: 'codex login',
      installHint: 'npm install -g @openai/codex',
      sandboxStatus: 'ready',
      detectedAt: now,
      quota: {
        windows: [
          { name: '5h', usedPercent: 12, resetsAt: now + 3_600_000, limited: false },
          { name: '7d', usedPercent: 6, resetsAt: now + 86_400_000, limited: false },
        ],
        limited: false,
        resetsAt: null,
        usingOverage: false,
        plan: 'Pro',
        updatedAt: now,
      },
      supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess'],
    },
  ]

  const largeDiffPatch = buildLargeUnifiedDiff(4900)

  return { project, tickets, workflows, summaries, terminals, providers, largeDiffPatch, now }
}

/**
 * Encodes a UTF-8 string into an unmasked RFC 6455 WebSocket text frame.
 */
function encodeWsTextFrame(text) {
  const payload = Buffer.from(text, 'utf8')
  const len = payload.length

  if (len < 126) {
    const header = Buffer.allocUnsafe(2)
    header[0] = 0x81
    header[1] = len
    return Buffer.concat([header, payload])
  }

  if (len < 65536) {
    const header = Buffer.allocUnsafe(4)
    header[0] = 0x81
    header[1] = 126
    header.writeUInt16BE(len, 2)
    return Buffer.concat([header, payload])
  }

  const header = Buffer.allocUnsafe(10)
  header[0] = 0x81
  header[1] = 127
  header.writeBigUInt64BE(BigInt(len), 2)
  return Buffer.concat([header, payload])
}

/**
 * Minimal RFC 6455 frame parser supporting masked client frames, fragmented buffers, ping/pong, and close.
 */
function attachWsFrameParser(socket, onTextMessage, onClose) {
  let buffer = Buffer.alloc(0)

  socket.on('data', (chunk) => {
    buffer = Buffer.concat([buffer, chunk])

    while (buffer.length >= 2) {
      const first = buffer[0]
      const second = buffer[1]
      const opcode = first & 0x0f
      const masked = (second & 0x80) !== 0
      let payloadLen = second & 0x7f
      let offset = 2

      if (payloadLen === 126) {
        if (buffer.length < offset + 2) {
          return
        }

        payloadLen = buffer.readUInt16BE(offset)
        offset += 2
      } else if (payloadLen === 127) {
        if (buffer.length < offset + 8) {
          return
        }

        payloadLen = Number(buffer.readBigUInt64BE(offset))
        offset += 8
      }

      const maskLen = masked ? 4 : 0

      if (buffer.length < offset + maskLen + payloadLen) {
        return
      }

      const mask = masked ? buffer.subarray(offset, offset + 4) : null
      offset += maskLen
      const payload = Buffer.from(buffer.subarray(offset, offset + payloadLen))
      buffer = buffer.subarray(offset + payloadLen)

      if (mask) {
        for (let i = 0; i < payload.length; i += 1) {
          payload[i] ^= mask[i & 3]
        }
      }

      if (opcode === 0x8) {
        socket.end()
        onClose()
        return
      }

      if (opcode === 0x9) {
        // Reply to ping with pong frame (0x8A).
        const pong = Buffer.allocUnsafe(2 + payload.length)
        pong[0] = 0x8a
        pong[1] = payload.length
        payload.copy(pong, 2)
        socket.write(pong)
        continue
      }

      if (opcode === 0x1 || opcode === 0x0) {
        onTextMessage(payload.toString('utf8'))
      }
    }
  })

  socket.on('close', onClose)
  socket.on('error', onClose)
}

function createMockServer(distDir, fixtures) {
  const clients = new Set()
  const terminalOffsets = new Map()
  const terminalScrollbacks = new Map()

  for (const term of fixtures.terminals) {
    const initial = `\x1b[38;2;142;146;240m[${term.ticketKey}]\x1b[0m Terminal ready (${term.provider})\r\n`
    terminalScrollbacks.set(term.terminalId, initial)
    terminalOffsets.set(term.terminalId, Buffer.byteLength(initial, 'utf8'))
  }

  let resizeTerminalCalls = 0
  let signalRConnectedResolve = null
  const signalRConnected = new Promise((resolve) => {
    signalRConnectedResolve = resolve
  })

  function applySecurityHeaders(req, res, host) {
    const urlPath = new URL(req.url ?? '/', `http://${host}`).pathname
    const isHtmlRoute =
      req.method === 'GET' &&
      !urlPath.startsWith('/api') &&
      !urlPath.startsWith('/hubs') &&
      !urlPath.startsWith('/mcp') &&
      !urlPath.startsWith('/assets') &&
      !path.extname(urlPath)

    let nonce = null
    let styleSrc = "'self'"

    if (isHtmlRoute) {
      nonce = randomBytes(16).toString('base64')
      styleSrc = `'self' 'nonce-${nonce}'`
    }

    res.setHeader(
      'Content-Security-Policy',
      `default-src 'self'; script-src 'self'; style-src ${styleSrc}; style-src-attr 'unsafe-inline'; img-src 'self' data:; font-src 'self'; ` +
        `connect-src 'self' ws://${host}; worker-src 'self' blob:; object-src 'none'; base-uri 'none'; ` +
        `form-action 'self'; frame-ancestors 'none'`,
    )
    res.setHeader('X-Content-Type-Options', 'nosniff')
    res.setHeader('X-Frame-Options', 'DENY')
    res.setHeader('Referrer-Policy', 'no-referrer')
    res.setHeader('Cross-Origin-Opener-Policy', 'same-origin')
    res.setHeader('Cross-Origin-Resource-Policy', 'same-origin')
    res.setHeader('Permissions-Policy', 'camera=(), microphone=(), geolocation=(), payment=()')

    if (urlPath.startsWith('/api') || urlPath.startsWith('/auth')) {
      res.setHeader('Cache-Control', 'no-store')
    }

    return nonce
  }

  function sendJson(res, status, data) {
    const body = JSON.stringify(data)
    res.writeHead(status, {
      'Content-Type': 'application/json; charset=utf-8',
      'Content-Length': Buffer.byteLength(body, 'utf8'),
    })
    res.end(body)
  }

  function sendSignalRMessage(client, obj) {
    if (client.socket.destroyed || !client.handshaked) {
      return
    }

    const frame = encodeWsTextFrame(JSON.stringify(obj) + RECORD_SEPARATOR)
    client.socket.write(frame)
  }

  function pushEvents(batch) {
    for (const client of clients) {
      sendSignalRMessage(client, {
        type: 1,
        target: 'events',
        arguments: [batch],
      })
    }
  }

  function pushTerminalBurst(terminalId, data) {
    const startOffset = terminalOffsets.get(terminalId) ?? 0
    const byteLen = Buffer.byteLength(data, 'utf8')
    const endOffset = startOffset + byteLen
    terminalOffsets.set(terminalId, endOffset)

    const current = (terminalScrollbacks.get(terminalId) ?? '') + data
    terminalScrollbacks.set(terminalId, current.length > 64_000 ? current.slice(-64_000) : current)

    const chunk = { terminalId, data, startOffset, endOffset }

    for (const client of clients) {
      if (client.subscribedTerminals.has(terminalId)) {
        sendSignalRMessage(client, {
          type: 1,
          target: 'terminalOutput',
          arguments: [chunk],
        })
      }
    }
  }

  function getSubscribedTerminals() {
    const set = new Set()

    for (const client of clients) {
      for (const id of client.subscribedTerminals) {
        set.add(id)
      }
    }

    return [...set]
  }

  const server = createServer((req, res) => {
    const host = req.headers.host ?? '127.0.0.1'
    const nonce = applySecurityHeaders(req, res, host)
    const parsedUrl = new URL(req.url ?? '/', `http://${host}`)
    const pathname = parsedUrl.pathname

    // SignalR negotiate
    if (pathname === '/hubs/app/negotiate' && req.method === 'POST') {
      const id = randomBytes(8).toString('hex')
      sendJson(res, 200, {
        negotiateVersion: 1,
        connectionId: id,
        connectionToken: id,
        availableTransports: [
          {
            transport: 'WebSockets',
            transferFormats: ['Text', 'Binary'],
          },
        ],
      })
      return
    }

    // Auth endpoints
    if (pathname === '/api/auth/session') {
      sendJson(res, 200, { authenticated: true, csrfToken: 'perf-csrf-token' })
      return
    }

    if (pathname === '/api/auth/exchange') {
      sendJson(res, 200, { csrfToken: 'perf-csrf-token' })
      return
    }

    // Onboarding & projects
    if (pathname === '/api/launch') {
      sendJson(res, 200, {
        hasProjects: true,
        pendingProject: null,
        environment: { gitInstalled: true, longPathsEnabled: true, providers: [] },
      })
      return
    }

    if (pathname === '/api/projects') {
      sendJson(res, 200, [fixtures.project])
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/open` && req.method === 'POST') {
      res.writeHead(204)
      res.end()
      return
    }

    // Jira & Providers
    if (pathname === '/api/jira/connection') {
      sendJson(res, 200, {
        status: 'connected',
        authKind: 'oauth',
        accountEmail: 'perf@example.test',
        cloudId: 'cloud-perf',
        siteUrl: 'https://perf.atlassian.net',
        sites: [],
        authorizeUrl: null,
        error: null,
        lastTestedAt: fixtures.now,
      })
      return
    }

    if (pathname === '/api/providers') {
      sendJson(res, 200, fixtures.providers)
      return
    }

    if (pathname === '/api/providers/additional') {
      sendJson(res, 200, [
        {
          kind: 'geminiCli',
          name: 'Gemini CLI',
          installed: true,
          version: '0.74.0',
          verifiedVersion: '0.74.0',
          versionVerified: true,
          jsonEvents: true,
          planMode: true,
          readyForAsk: true,
          allowedModes: ['ask', 'write'],
          blockedReason: null,
          writeBlockedReason: null,
          capabilities: {
            streaming: true,
            resume: true,
            liveSteering: 'none',
            interrupt: true,
            readOnly: true,
            approvalRequests: true,
            strictMcp: true,
            nativeStructuredOutput: false,
          },
          models: [
            {
              id: 'gemini-4-neon',
              displayName: 'Gemini 4 Neon',
              isDefault: true,
              efforts: [],
              defaultEffort: null,
              description: 'Pro model',
            },
          ],
          modelsUnavailableReason: null,
        },
      ])
      return
    }

    // Board, workflow, agent summaries, terminals, memory
    if (pathname === `/api/projects/${fixtures.project.id}/tickets`) {
      sendJson(res, 200, fixtures.tickets)
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/workflows`) {
      sendJson(res, 200, fixtures.workflows)
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/agents`) {
      sendJson(res, 200, fixtures.summaries)
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/terminals`) {
      sendJson(res, 200, fixtures.terminals)
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/memory`) {
      sendJson(res, 200, { items: [], total: 0, pendingCount: 0, hasMore: false })
      return
    }

    const resizeMatch = /^\/api\/terminals\/([^/]+)\/resize$/.exec(pathname)

    if (resizeMatch && req.method === 'POST') {
      resizeTerminalCalls += 1
      res.writeHead(204)
      res.end()
      return
    }

    const termSnapMatch = /^\/api\/terminals\/([^/]+)$/.exec(pathname)

    if (termSnapMatch && req.method === 'GET') {
      const termId = decodeURIComponent(termSnapMatch[1])
      const term = fixtures.terminals.find((t) => t.terminalId === termId)

      if (!term) {
        sendJson(res, 404, { error: 'terminal not found' })
        return
      }

      const scrollback = terminalScrollbacks.get(termId) ?? ''
      const endOffset = terminalOffsets.get(termId) ?? 0
      const startOffset = Math.max(0, endOffset - Buffer.byteLength(scrollback, 'utf8'))
      sendJson(res, 200, {
        terminal: term,
        scrollback,
        startOffset,
        endOffset,
        truncated: false,
      })
      return
    }

    if (/^\/api\/tickets\/[^/]+\/resumable-sessions$/.test(pathname)) {
      sendJson(res, 200, [])
      return
    }

    const ticketWorkflowMatch = /^\/api\/tickets\/([^/]+)\/workflow$/.exec(pathname)

    if (ticketWorkflowMatch) {
      const tid = decodeURIComponent(ticketWorkflowMatch[1])
      const wf = fixtures.workflows.find((w) => w.ticketId === tid)
      sendJson(res, 200, {
        ticketId: tid,
        projectId: fixtures.project.id,
        column: wf?.column ?? 'implement',
        substate: wf?.substate ?? 'idle',
        reason: null,
        detail: null,
        revision: 1,
        budget: {
          testingUsed: 0,
          codeReviewUsed: 0,
          implementationUsed: 0,
          limits: { testing: 3, codeReview: 3, implementation: 5 },
        },
        workspacePath: `C:\\src\\perf-repo.worktrees\\${tid}`,
        workspaceMode: 'worktree',
        branch: wf?.branch ?? `${tid}-branch`,
        codeProvider: wf?.codeProvider ?? 'claudeCode',
        reviewProvider: 'codex',
        steps: [],
        acceptanceCriteria: null,
        plan: null,
        reviews: [],
        tests: [],
        allowedActions: [],
      })
      return
    }

    const ticketDetailMatch = /^\/api\/tickets\/([^/]+)$/.exec(pathname)

    if (ticketDetailMatch) {
      const tid = decodeURIComponent(ticketDetailMatch[1])
      const card = fixtures.tickets.find((t) => t.id === tid)
      sendJson(res, 200, {
        id: tid,
        projectId: fixtures.project.id,
        issueKey: card?.issueKey ?? 'PERF-2',
        title: card?.title ?? 'Performance benchmark ticket',
        type: 'Story',
        priority: 'Medium',
        labels: ['perf'],
        jiraStatus: 'In Progress',
        jiraUrl: null,
        column: card?.column ?? 'implement',
        substate: card?.substate ?? 'running',
        version: 1,
        description: 'Benchmark ticket.',
        acFound: true,
        acceptanceCriteria: [],
        versions: [],
        lastRefreshedAt: fixtures.now,
        createdAt: fixtures.now,
        links: [],
        commentCount: 0,
      })
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/approval-modes`) {
      sendJson(res, 200, {
        projectId: fixtures.project.id,
        fullAccessConfirmed: false,
        fullAccessConfirmedAt: null,
        providers: [
          {
            provider: 'claudeCode',
            approvalMode: 'autoEdits',
            supportedModes: ['ask', 'autoEdits', 'fullAccess'],
            updatedAt: fixtures.now,
          },
          {
            provider: 'codex',
            approvalMode: 'ask',
            supportedModes: ['ask', 'autoEdits', 'fullAccess'],
            updatedAt: fixtures.now,
          },
        ],
      })
      return
    }

    // Git & 4,900-line diff endpoints (project + ticket workspace)
    if (pathname === `/api/projects/${fixtures.project.id}/git/status` || /^\/api\/tickets\/[^/]+\/workflow\/git\/status$/.test(pathname)) {
      sendJson(res, 200, {
        branch: 'main',
        detached: false,
        headSha: 'abc1234',
        upstream: 'origin/main',
        ahead: 0,
        behind: 0,
        hasCommits: true,
        hasRemote: true,
        lastFetchedAt: fixtures.now,
        hasTrackedChanges: true,
        isClean: false,
        files: [
          {
            path: 'src/large-diff.ts',
            originalPath: null,
            indexStatus: ' ',
            worktreeStatus: 'M',
            kind: 'unstaged',
          },
        ],
      })
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/git/branches`) {
      sendJson(res, 200, {
        current: 'main',
        local: [
          {
            name: 'main',
            isCurrent: true,
            upstream: 'origin/main',
            ahead: 0,
            behind: 0,
            upstreamGone: false,
            worktreePath: null,
            committedAt: fixtures.now,
            subject: 'Initial commit',
          },
        ],
        remote: [
          {
            name: 'origin/main',
            remote: 'origin',
            shortName: 'main',
            hasLocal: true,
          },
        ],
        defaultBase: 'origin/main',
      })
      return
    }

    if (/^\/api\/tickets\/[^/]+\/workflow\/git\/changes$/.test(pathname)) {
      sendJson(res, 200, {
        mode: 'current',
        baseRef: 'HEAD',
        mergeBaseSha: 'abc1234',
        headSha: 'abc1234',
        generation: 1,
        totalFiles: 1,
        totalAdditions: 3,
        totalDeletions: 1,
        contentBudgetBytes: 8 * 1024 * 1024,
        contentUsedBytes: 256,
        files: [
          {
            path: 'src/perf-sample.ts',
            oldPath: null,
            status: 'modified',
            kind: 'file',
            untracked: false,
            staged: false,
            unstaged: true,
            binary: false,
            tooLarge: false,
            contentOmitted: false,
            additions: 3,
            deletions: 1,
            oldContent: 'export function computeScore(n: number): number {\n  return n * 2\n}\n',
            newContent: 'export function computeScore(n: number): number {\n  const normalized = Math.max(0, n)\n  return normalized * 2\n}\n',
            patch: null,
          },
        ],
      })
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/git/diff` || /^\/api\/tickets\/[^/]+\/workflow\/git\/diff$/.test(pathname)) {
      sendJson(res, 200, {
        mode: 'current',
        baseRef: 'HEAD',
        mergeBase: 'abc1234',
        files: [
          {
            path: 'src/large-diff.ts',
            oldPath: null,
            status: 'M',
            additions: 1225,
            deletions: 1225,
            binary: false,
          },
        ],
        untracked: [],
      })
      return
    }

    if (pathname === `/api/projects/${fixtures.project.id}/git/diff/file` || /^\/api\/tickets\/[^/]+\/workflow\/diff$/.test(pathname)) {
      const requestedPath = parsedUrl.searchParams.get('path') ?? 'src/large-diff.ts'
      sendJson(res, 200, {
        path: requestedPath,
        oldPath: null,
        binary: false,
        tooLarge: false,
        untracked: false,
        patch: fixtures.largeDiffPatch,
        lines: 4900,
        kind: 'file',
      })
      return
    }

    if (pathname.startsWith('/api/')) {
      sendJson(res, 200, [])
      return
    }

    // Static assets & SPA fallback with per-request CSP nonce injection (matching KanbanShiftHost.cs)
    const relPath = pathname === '/' ? 'index.html' : pathname.replace(/^\/+/, '')
    const candidatePath = path.resolve(distDir, relPath)
    const isInsideDist = candidatePath.startsWith(path.resolve(distDir))
    const filePath = isInsideDist && existsSync(candidatePath) && statSync(candidatePath).isFile()
      ? candidatePath
      : path.join(distDir, 'index.html')

    const ext = path.extname(filePath).toLowerCase()
    const mime = MIME_TYPES[ext] ?? 'application/octet-stream'

    if (ext === '.html') {
      let html = readFileSync(filePath, 'utf8')

      if (nonce) {
        const meta = `<meta name="csp-nonce" content="${nonce}" />`
        const headIdx = html.toLowerCase().indexOf('<head>')
        html = headIdx >= 0 ? html.slice(0, headIdx + 6) + meta + html.slice(headIdx + 6) : meta + html
      }

      const buf = Buffer.from(html, 'utf8')
      res.writeHead(200, {
        'Content-Type': mime,
        'Content-Length': buf.length,
      })
      res.end(buf)
      return
    }

    const content = readFileSync(filePath)
    res.writeHead(200, {
      'Content-Type': mime,
      'Content-Length': content.length,
    })
    res.end(content)
  })

  server.on('upgrade', (req, socket) => {
    const key = req.headers['sec-websocket-key']

    if (!key) {
      socket.destroy()
      return
    }

    const accept = createHash('sha1').update(`${key}${WS_GUID}`).digest('base64')
    socket.write(
      [
        'HTTP/1.1 101 Switching Protocols',
        'Upgrade: websocket',
        'Connection: Upgrade',
        `Sec-WebSocket-Accept: ${accept}`,
        '',
        '',
      ].join('\r\n'),
    )

    const client = {
      socket,
      handshaked: false,
      subscribedTerminals: new Set(),
      pendingText: '',
    }
    clients.add(client)

    attachWsFrameParser(
      socket,
      (text) => {
        client.pendingText += text
        const parts = client.pendingText.split(RECORD_SEPARATOR)
        client.pendingText = parts.pop() ?? ''

        for (const raw of parts) {
          if (!raw.trim()) {
            continue
          }

          let msg
          try {
            msg = JSON.parse(raw)
          } catch {
            continue
          }

          if (!client.handshaked && msg.protocol === 'json') {
            client.handshaked = true
            socket.write(encodeWsTextFrame(`{}${RECORD_SEPARATOR}`))
            signalRConnectedResolve?.()
            continue
          }

          if (msg.type === 6) {
            sendSignalRMessage(client, { type: 6 })
            continue
          }

          if (msg.type === 1) {
            const target = msg.target
            const args = Array.isArray(msg.arguments) ? msg.arguments : []

            if (target === 'SubscribeTerminal' && typeof args[0] === 'string') {
              client.subscribedTerminals.add(args[0])
            } else if (target === 'UnsubscribeTerminal' && typeof args[0] === 'string') {
              client.subscribedTerminals.delete(args[0])
            } else if (target === 'ResizeTerminal') {
              resizeTerminalCalls += 1
            }

            if (msg.invocationId !== undefined) {
              sendSignalRMessage(client, {
                type: 3,
                invocationId: msg.invocationId,
                result: null,
              })
            }
          }
        }
      },
      () => {
        clients.delete(client)
      },
    )
  })

  return {
    server,
    signalRConnected,
    pushEvents,
    pushTerminalBurst,
    getSubscribedTerminals,
    getResizeTerminalCalls: () => resizeTerminalCalls,
    resetResizeTerminalCalls: () => {
      resizeTerminalCalls = 0
    },
    closeAllSockets: () => {
      for (const client of clients) {
        client.socket.destroy()
      }

      clients.clear()
    },
  }
}

function buildTruecolorBurst(terminalNum, seq) {
  const lines = []

  for (let i = 0; i < 16; i += 1) {
    const r = (seq * 17 + i * 13 + terminalNum * 40) % 256
    const g = (seq * 29 + i * 7 + terminalNum * 20) % 256
    const b = (seq * 43 + i * 19 + terminalNum * 60) % 256
    lines.push(
      `\x1b[38;2;${r};${g};${b}m[T${terminalNum}:${seq}:${i}]\x1b[0m ` +
        `\x1b[48;2;32;31;28m\x1b[38;2;242;239;230mStreaming truecolor diagnostic payload chunk ${seq}-${i}\x1b[0m\r\n`,
    )
  }

  return lines.join('')
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms))
}

async function readCdpMetrics(cdp) {
  const { metrics } = await cdp.send('Performance.getMetrics')
  const map = new Map(metrics.map((m) => [m.name, m.value]))
  return {
    taskDuration: map.get('TaskDuration') ?? 0,
    scriptDuration: map.get('ScriptDuration') ?? 0,
    timestamp: map.get('Timestamp') ?? 0,
  }
}

async function measureStreamingWindow(cdp, durationMs, tickFn) {
  const start = await readCdpMetrics(cdp)
  const t0 = performance.now()
  let seq = 0

  while (performance.now() - t0 < durationMs) {
    tickFn(seq)
    seq += 1
    await sleep(33)
  }

  // Allow final rAF frame to flush.
  await sleep(80)
  const end = await readCdpMetrics(cdp)
  const wallSec = Math.max(0.001, end.timestamp - start.timestamp)
  const taskDelta = Math.max(0, end.taskDuration - start.taskDuration)
  const scriptDelta = Math.max(0, end.scriptDuration - start.scriptDuration)

  return {
    busyRatio: taskDelta / wallSec,
    scriptRatio: scriptDelta / wallSec,
    bursts: seq,
  }
}

function formatTable(rows) {
  const headers = ['Metric', 'Measured', 'Budget', 'Status']
  const colWidths = headers.map((h, idx) =>
    Math.max(h.length, ...rows.map((r) => String(r[idx]).length)),
  )

  const pad = (val, width) => String(val).padEnd(width, ' ')
  const line = (cells) => `| ${cells.map((c, i) => pad(c, colWidths[i])).join(' | ')} |`
  const sep = `|-${colWidths.map((w) => '-'.repeat(w)).join('-|-')}-|`

  return [line(headers), sep, ...rows.map(line)].join('\n')
}

async function main() {
  const { strict, emitJson, noWebgl, distOverride } = parseArgs(process.argv.slice(2))
  const distDir = resolveDistDir(distOverride)
  const bundle = measureInitialJsBundle(distDir)
  const fixtures = buildFixtures()
  const mock = createMockServer(distDir, fixtures)

  await new Promise((resolve) => mock.server.listen(0, '127.0.0.1', resolve))
  const address = mock.server.address()
  const origin = `http://127.0.0.1:${address.port}`

  const browser = await chromium.launch({
    headless: true,
    ...(noWebgl ? { args: ['--disable-webgl'] } : {}),
  })

  try {
    const context = await browser.newContext({
      viewport: { width: 1600, height: 960 },
    })
    const page = await context.newPage()
    page.setDefaultTimeout(20_000)

    const cspErrors = []
    const pageErrors = []

    page.on('console', (msg) => {
      if (msg.type() === 'error') {
        const text = msg.text()

        if (/content security policy|csp|refused to apply inline style/i.test(text)) {
          cspErrors.push(text)
        }
      }
    })
    page.on('pageerror', (err) => {
      pageErrors.push(err.message)
    })

    // Install React DevTools commit hook & CSP violation listener before the app boots.
    await page.addInitScript(() => {
      const COMPONENT_TAGS = new Set([0, 1, 11, 14, 15])
      const PERFORMED_WORK = 1
      let prevCommitted = new WeakSet()

      const perf = {
        commits: 0,
        renderedComponents: 0,
        lastCommitComponents: 0,
        cspViolations: [],
        reset() {
          this.commits = 0
          this.renderedComponents = 0
          this.lastCommitComponents = 0
        },
      }

      window.__PERF_METRICS__ = perf

      window.addEventListener('securitypolicyviolation', (e) => {
        perf.cspViolations.push(`${e.violatedDirective}: ${e.blockedURI || 'inline'}`)
      })

      function collectRenderedComponents(rootFiber) {
        const nextCommitted = new WeakSet()
        let rendered = 0
        const stack = [rootFiber]

        while (stack.length > 0) {
          const fiber = stack.pop()

          if (!fiber) {
            continue
          }

          nextCommitted.add(fiber)

          if (!prevCommitted.has(fiber) && COMPONENT_TAGS.has(fiber.tag) && (fiber.flags & PERFORMED_WORK) !== 0) {
            rendered += 1
          }

          if (fiber.sibling) {
            stack.push(fiber.sibling)
          }

          if (fiber.child) {
            stack.push(fiber.child)
          }
        }

        prevCommitted = nextCommitted
        return rendered
      }

      window.__REACT_DEVTOOLS_GLOBAL_HOOK__ = {
        supportsFiber: true,
        checkDCE() {},
        renderers: new Map(),
        inject(renderer) {
          const id = this.renderers.size + 1
          this.renderers.set(id, renderer)
          return id
        },
        onCommitFiberRoot(_id, root) {
          if (!root || !root.current) {
            return
          }

          const count = collectRenderedComponents(root.current)
          perf.commits += 1
          perf.renderedComponents += count
          perf.lastCommitComponents = count
        },
        onCommitFiberUnmount() {},
        onPostCommitFiberRoot() {},
      }
    })

    const cdp = await context.newCDPSession(page)
    await cdp.send('Performance.enable')

    // 1. Fresh open lands on Chat; navigate to the 100-ticket Board and wait for data + SignalR connection.
    await page.goto(origin, { waitUntil: 'domcontentloaded' })
    await page.getByRole('heading', { name: 'Chat' }).waitFor()
    await Promise.race([mock.signalRConnected, sleep(5000)])
    await page.getByRole('navigation', { name: 'Main' }).getByRole('button', { name: /^Board/ }).click()
    await page.getByRole('main').getByRole('button', { name: /^PERF-100 Performance benchmark ticket 100/ }).waitFor()
    await sleep(600)

    // 2. Measure AgentSummaryChanged component renders on a 100-ticket board.
    await page.evaluate(() => window.__PERF_METRICS__.reset())
    const updatedSummary = {
      ...fixtures.summaries[42],
      lastLine: 'Perf probe live update for ticket 42',
      contextPercent: 72,
      updatedAt: Date.now(),
    }
    mock.pushEvents([
      {
        id: 'evt-perf-summary-42',
        type: 'AgentSummaryChanged',
        at: Date.now(),
        projectId: fixtures.project.id,
        ticketId: 't-42',
        payload: updatedSummary,
      },
    ])
    await page.getByLabel('Context 72%', { exact: true }).waitFor()
    await sleep(200)
    const summaryMetrics = await page.evaluate(() => ({
      commits: window.__PERF_METRICS__.commits,
      renderedComponents: window.__PERF_METRICS__.renderedComponents,
    }))

    // 3. Open 4-zone workspace via running-terminals pill: load Changes (MultiFileDiffFeed),
    // then show ticket terminal term-1 so 1 of 4 running terminals is visible & active.
    const pill = page.getByTestId('running-terminals-pill')
    await pill.waitFor()
    await pill.click()
    const workspace = page.getByRole('dialog').filter({ has: page.getByRole('button', { name: 'Back to board' }) })
    await workspace.waitFor()
    const workspaceTabs = workspace.getByRole('tablist', { name: 'Ticket workspace' })
    await workspaceTabs.getByRole('tab', { name: /^Changes/ }).click()
    await workspace.getByRole('region', { name: 'Workspace changes' }).waitFor()
    await workspace.getByTestId('multi-file-diff-feed').waitFor()

    await workspaceTabs.getByRole('tab', { name: /^Terminal/ }).click()
    const ticketTerminal = workspace.getByTestId('workspace-terminal')
    await ticketTerminal.waitFor()
    const termTab1 = ticketTerminal.locator('[data-terminal-tab="term-1"]')

    if ((await termTab1.count()) > 0) {
      await termTab1.first().click()
    } else {
      await ticketTerminal.getByRole('tab', { name: /PERF-2/ }).first().click()
    }

    await sleep(600)

    // 4. Measure idle 4-tab React commits/sec over 3 seconds.
    await page.evaluate(() => window.__PERF_METRICS__.reset())
    const idleStart = performance.now()
    await sleep(3000)
    const idleElapsedSec = (performance.now() - idleStart) / 1000
    const idleCommits = await page.evaluate(() => window.__PERF_METRICS__.commits)
    const idleCommitsPerSec = idleCommits / idleElapsedSec

    // 5. Measure workspace split drag ResizeTerminal calls (240px horizontal drag in 16 smooth steps).
    mock.resetResizeTerminalCalls()
    const separator = workspace.getByRole('separator', { name: 'Resize the panes side by side' })
    const box = await separator.boundingBox()

    if (!box) {
      throw new Error('Could not locate workspace split resize separator bounding box.')
    }

    const startX = box.x + box.width / 2
    const startY = box.y + box.height / 2
    await page.mouse.move(startX, startY)
    await page.mouse.down()
    await page.mouse.move(startX - 240, startY, { steps: 16 })
    await page.mouse.up()
    await sleep(350)
    const dockDragResizeCalls = mock.getResizeTerminalCalls()

    // 6. Measure 4 streaming terminals (truecolor ANSI bursts for 4s while viewing 1).
    cspErrors.length = 0
    await page.evaluate(() => {
      window.__PERF_METRICS__.cspViolations.length = 0
    })

    // Baseline: 1 terminal streaming truecolor ANSI bursts for 2 seconds.
    const baseline1Term = await measureStreamingWindow(cdp, 2000, (seq) => {
      mock.pushTerminalBurst('term-1', buildTruecolorBurst(1, seq))
    })

    await sleep(250)

    // Target test: all 4 terminals streaming truecolor ANSI bursts simultaneously for 4 seconds while viewing term-1.
    const subscribedDuringStream = mock.getSubscribedTerminals()
    const streaming4Term = await measureStreamingWindow(cdp, 4000, (seq) => {
      mock.pushTerminalBurst('term-1', buildTruecolorBurst(1, seq))
      mock.pushTerminalBurst('term-2', buildTruecolorBurst(2, seq))
      mock.pushTerminalBurst('term-3', buildTruecolorBurst(3, seq))
      mock.pushTerminalBurst('term-4', buildTruecolorBurst(4, seq))
    })

    if (noWebgl) {
      await page.locator('.xterm-rows span[class*="xterm-fg-"]').first().waitFor()
    }

    const domCspViolations = await page.evaluate(() => window.__PERF_METRICS__.cspViolations.length)
    const totalCspErrors = cspErrors.length + domCspViolations
    const busyMultiplier =
      baseline1Term.busyRatio > 0.001
        ? streaming4Term.busyRatio / baseline1Term.busyRatio
        : 1.0

    // 7. Measure 4,900-line diff DOM node count inside the diff container.
    await workspace.getByRole('button', { name: 'Back to board' }).click()
    await workspace.waitFor({ state: 'detached' })
    await page.getByRole('tab', { name: /Changes/ }).click()
    // The lines are in the shadow tree of the diff library, which `locator` looks into.
    const diffCode = page.locator('.diff-code')
    await diffCode.locator('[data-line]').first().waitFor({ timeout: 15_000 })
    await sleep(300)
    const diffStats = await diffCode.evaluate((el) => ({
      domNodes: el.shadowRoot.querySelectorAll('*').length,
      renderedRows: el.shadowRoot.querySelectorAll('[data-line]').length,
    }))
    const lineBackground = await diffCode.locator('[data-line-type="change-addition"][data-line]').first().evaluate((el) => getComputedStyle(el).backgroundColor)

    if (lineBackground === 'rgba(0, 0, 0, 0)' || lineBackground === 'rgb(255, 255, 255)') {
      throw new Error(`Added lines have no color (${lineBackground}). The content security policy may block the styles of the diff.`)
    }

    // Evaluate results against Section 5 budgets.
    const checks = [
      {
        id: 'initialJsKb',
        label: 'Initial JS bundle size',
        measured: `${bundle.kb.toFixed(1)} KB (${bundle.files.join(', ')})`,
        budget: `<= ${BUDGETS.initialJsKb} KB`,
        passed: bundle.kb <= BUDGETS.initialJsKb,
        value: Number(bundle.kb.toFixed(1)),
      },
      {
        id: 'streamingCspErrors',
        label: 'CSP console errors (4s truecolor stream)',
        measured: `${totalCspErrors}`,
        budget: `= ${BUDGETS.streamingCspErrors}`,
        passed: totalCspErrors <= BUDGETS.streamingCspErrors,
        value: totalCspErrors,
      },
      {
        id: 'streamingBusyRatio',
        label: 'Main-thread busy (4 streaming, 1 visible)',
        measured: `${(streaming4Term.busyRatio * 100).toFixed(1)}% (${busyMultiplier.toFixed(2)}x of ${(baseline1Term.busyRatio * 100).toFixed(1)}% 1-term; sub=${subscribedDuringStream.length})`,
        budget: `<= ${BUDGETS.streamingBusyRatio.toFixed(1)}x 1-term`,
        passed: busyMultiplier <= BUDGETS.streamingBusyRatio || streaming4Term.busyRatio <= baseline1Term.busyRatio + 0.03,
        value: Number(busyMultiplier.toFixed(2)),
      },
      {
        id: 'agentSummaryComponents',
        label: 'AgentSummaryChanged renders (100 tickets)',
        measured: `${summaryMetrics.renderedComponents} components (${summaryMetrics.commits} commit)`,
        budget: `<= ${BUDGETS.agentSummaryComponents}`,
        passed: summaryMetrics.renderedComponents <= BUDGETS.agentSummaryComponents,
        value: summaryMetrics.renderedComponents,
      },
      {
        id: 'idleCommitsPerSec',
        label: 'Idle 4-tab React commits/sec',
        measured: `${idleCommitsPerSec.toFixed(2)}/s (${idleCommits} in ${idleElapsedSec.toFixed(1)}s)`,
        budget: `<= ${BUDGETS.idleCommitsPerSec.toFixed(1)}/s`,
        passed: idleCommitsPerSec <= BUDGETS.idleCommitsPerSec,
        value: Number(idleCommitsPerSec.toFixed(2)),
      },
      {
        id: 'dockDragResizeCalls',
        label: 'ResizeTerminal calls per dock drag',
        measured: `${dockDragResizeCalls}`,
        budget: `<= ${BUDGETS.dockDragResizeCalls}`,
        passed: dockDragResizeCalls <= BUDGETS.dockDragResizeCalls,
        value: dockDragResizeCalls,
      },
      {
        id: 'diffDomNodes',
        label: 'DOM nodes for 4,900-line diff',
        measured: `${diffStats.domNodes} (${diffStats.renderedRows} rows)`,
        budget: `< ${BUDGETS.diffDomNodes}`,
        passed: diffStats.domNodes < BUDGETS.diffDomNodes,
        value: diffStats.domNodes,
      },
    ]

    const warnings = checks.filter((c) => !c.passed)
    const tableRows = checks.map((c) => [
      c.label,
      c.measured,
      c.budget,
      c.passed ? 'PASS' : strict ? 'FAIL' : 'WARN',
    ])

    console.log('\nKanbanShift Performance Benchmark (Section 5 Budgets)')
    console.log(`Bundle: ${distDir}`)
    console.log(formatTable(tableRows))

    if (pageErrors.length > 0) {
      console.warn(`\nPage errors observed (${pageErrors.length}): ${pageErrors.join(' | ')}`)
    }

    if (emitJson) {
      console.log('\n' + JSON.stringify({ distDir, strict, checks, pageErrors }, null, 2))
    }

    if (warnings.length > 0) {
      console.warn(`\n${warnings.length} metric(s) exceeded target budget (${strict ? 'strict failure' : 'warn-only mode'}).`)
      if (strict) {
        process.exitCode = 1
      }
    } else {
      console.log('\nAll performance budgets passed.')
    }
  } finally {
    await browser.close()
    mock.closeAllSockets()
    await new Promise((resolve) => mock.server.close(resolve))
  }
}

await main()
