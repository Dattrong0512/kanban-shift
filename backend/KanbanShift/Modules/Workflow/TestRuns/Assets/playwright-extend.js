// Written by KanbanShift next to the evidence of a test run, outside the repository (D34).
// It loads the project's own Playwright config and adds evidence, one retry and a JSON report. Nothing in the project changes.
// Playwright resolves relative paths against the folder of the config file, so every such path is made absolute first.
function extend(userConfig, settings, node) {
  const { path, fs, createRequire } = node
  const dir = settings.configDir
  const fromUser = createRequire(path.join(dir, 'playwright.config.js'))
  const absolute = (value) => (typeof value === 'string' && value ? path.resolve(dir, value) : value)
  const list = (value) => (value === undefined || value === null ? [] : Array.isArray(value) ? value : [value])

  if (!userConfig || typeof userConfig !== 'object') {
    return userConfig
  }

  if (userConfig['@playwright/test']) {
    throw new Error('KanbanShift cannot extend a component test config.')
  }

  const script = (value) => {
    if (typeof value !== 'string' || !value) {
      return value
    }

    const local = path.resolve(dir, value)
    return fs.existsSync(local) ? local : fromUser.resolve(value)
  }
  const scripts = (value) => (Array.isArray(value) ? value.map(script) : script(value))

  // A template that starts with a folder token is absolute once Playwright fills it in.
  const template = (value) =>
    typeof value !== 'string' || !value || /^\{(testDir|snapshotDir)\}/.test(value) || path.isAbsolute(value)
      ? value
      : dir.replace(/\\/g, '/') + '/' + value

  const expectOptions = (value) => {
    if (!value) {
      return value
    }

    const result = { ...value }
    for (const key of ['toHaveScreenshot', 'toMatchAriaSnapshot']) {
      if (result[key]) {
        result[key] = { ...result[key] }
        if (result[key].pathTemplate) {
          result[key].pathTemplate = template(result[key].pathTemplate)
        }
        if (result[key].stylePath) {
          result[key].stylePath = list(result[key].stylePath).map(absolute)
        }
      }
    }
    return result
  }

  const server = (value) => ({ ...value, cwd: value.cwd ? absolute(value.cwd) : dir })
  const servers = (value) => (Array.isArray(value) ? value.map(server) : server(value))

  // Video needs Playwright's own ffmpeg. Without it every test would fail, for example in projects that use the installed Edge or Chrome.
  const isMac = process.platform === 'darwin'
  const cacheFolder = () =>
    isMac ? path.join(process.env.HOME, 'Library', 'Caches') : process.env.LOCALAPPDATA || path.join(process.env.USERPROFILE, 'AppData', 'Local')
  const canRecordVideo = () => {
    try {
      let from = fromUser
      let core = null
      for (const name of ['@playwright/test', 'playwright', 'playwright-core']) {
        try {
          core = from.resolve(name + '/package.json')
          from = createRequire(core)
        } catch {
          // Not every version has all three packages.
        }
      }
      const root = path.dirname(core)
      const ffmpeg = JSON.parse(fs.readFileSync(path.join(root, 'browsers.json'), 'utf8')).browsers.find((b) => b.name === 'ffmpeg')
      const set = process.env.PLAYWRIGHT_BROWSERS_PATH
      const browsers =
        set === '0'
          ? path.join(root, '.local-browsers')
          : set
            ? path.resolve(process.env.INIT_CWD || process.cwd(), set)
            : path.join(cacheFolder(), 'ms-playwright')
      return fs.existsSync(path.join(browsers, 'ffmpeg-' + ffmpeg.revision, isMac ? 'ffmpeg-mac' : 'ffmpeg-win64.exe'))
    } catch {
      return false
    }
  }
  const video = canRecordVideo()

  const failuresOnly = settings.evidence === 'failures'
  const withMode = (value, mode) => (value && typeof value === 'object' ? { ...value, mode } : mode)
  const useOptions = (own, inherited) => ({
    ...own,
    screenshot: withMode(own?.screenshot ?? inherited?.screenshot, failuresOnly ? 'only-on-failure' : 'on'),
    ...(video ? { video: withMode(own?.video ?? inherited?.video, failuresOnly ? 'retain-on-failure' : 'on') } : {}),
    trace: withMode(own?.trace ?? inherited?.trace, failuresOnly ? 'retain-on-failure' : 'on'),
  })

  const hasRetries = (value) => (Array.isArray(value) ? value.some((entry) => entry?.count > 0) : value > 0)

  const paths = (value) => {
    const result = { ...value }
    for (const key of ['testDir', 'snapshotDir']) {
      if (result[key]) {
        result[key] = absolute(result[key])
      }
    }
    if (result.snapshotPathTemplate) {
      result.snapshotPathTemplate = template(result.snapshotPathTemplate)
    }
    if (result.expect) {
      result.expect = expectOptions(result.expect)
    }
    if (result.webServer) {
      result.webServer = servers(result.webServer)
    }
    return result
  }

  // The folder that Playwright's own reporters use when no output folder is set: next to the nearest package.json.
  const packageDir = () => {
    for (let current = dir; ; current = path.dirname(current)) {
      if (fs.existsSync(path.join(current, 'package.json'))) {
        return current
      }
      if (path.dirname(current) === current) {
        return process.cwd()
      }
    }
  }
  const builtInReporters = ['list', 'line', 'dot', 'json', 'junit', 'null', 'github', 'html', 'blob', 'markdown', 'failures', 'perfetto', 'coverage']
  const outputKeys = ['outputFile', 'outputFolder', 'outputDir', 'fileRoot']
  const reporter = ([name, options]) => {
    const result = { ...options }
    for (const key of outputKeys) {
      if (result[key]) {
        result[key] = absolute(result[key])
      }
    }
    if (name === 'html') {
      result.outputFolder ??= path.join(packageDir(), 'playwright-report')
      // The report server would keep the run open until its timeout.
      result.open = 'never'
    }
    if (name === 'blob' && !result.outputFile) {
      result.outputDir ??= path.join(packageDir(), 'blob-report')
    }
    if (name === 'junit') {
      result.fileRoot ??= dir
    }
    return [builtInReporters.includes(name) ? name : fromUser.resolve(name), result]
  }
  const reporters = userConfig.reporter
    ? (typeof userConfig.reporter === 'string' ? [[userConfig.reporter]] : userConfig.reporter).map(reporter)
    : [[process.env.CI ? 'dot' : 'list']]

  const result = {
    ...paths(userConfig),
    testDir: absolute(userConfig.testDir) || dir,
    outputDir: settings.outputDir,
    reporter: [...reporters, ['json', { outputFile: settings.reportFile }]],
    use: useOptions(userConfig.use),
  }
  // Playwright turns this on only when no test folder is set, and one is always set here.
  const noTestDir = !userConfig.testDir
  if (noTestDir && userConfig.respectGitIgnore === undefined) {
    result.respectGitIgnore = true
  }
  if (userConfig.tsconfig) {
    result.tsconfig = absolute(userConfig.tsconfig)
  }
  for (const key of ['globalSetup', 'globalTeardown']) {
    if (userConfig[key]) {
      result[key] = scripts(userConfig[key])
    }
  }
  if (!hasRetries(userConfig.retries)) {
    result.retries = 1
  }

  if (userConfig.projects) {
    result.projects = userConfig.projects.map((project) => {
      const own = { ...paths(project), outputDir: settings.outputDir, use: useOptions(project.use, userConfig.use) }
      if (project.testDir && noTestDir && userConfig.respectGitIgnore === undefined && project.respectGitIgnore === undefined) {
        own.respectGitIgnore = false
      }
      if (project.retries !== undefined && !hasRetries(project.retries)) {
        own.retries = 1
      }
      return own
    })
  }

  // What the JSON report does not say. Every worker loads this file, so only the first one writes it.
  const browserOf = (use) => use?.browserName ?? use?.defaultBrowserType
  const describe = (project) => ({
    name: project?.name ?? userConfig.name ?? '',
    browser: browserOf(project?.use) ?? browserOf(userConfig.use) ?? 'chromium',
    channel: project?.use?.channel ?? userConfig.use?.channel ?? null,
  })
  try {
    const info = { video, projects: userConfig.projects ? userConfig.projects.map(describe) : [describe()] }
    fs.writeFileSync(settings.infoFile, JSON.stringify(info), { flag: 'wx' })
  } catch {
    // Already written.
  }

  return result
}
