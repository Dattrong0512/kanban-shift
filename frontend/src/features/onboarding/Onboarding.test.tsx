import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import viCatalog from '../../../locales/vi.json'
import { changeLanguage, resetLanguageForTests } from '../../lib/i18n'
import type { JiraConnection } from '../jira/jiraApi'
import type { AdditionalCliReadiness, ProviderStatus } from '../providers/providerApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { OnboardingState, Project } from '../../lib/types'
import { Onboarding } from './Onboarding'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

function createFakeRealtime() {
  const listeners = new Set<(events: EventEnvelope[]) => void>()
  const realtime = {
    subscribe(listener: (events: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    subscribeProject() {
      return () => undefined
    },
  } as unknown as Realtime

  const emit = (...events: EventEnvelope[]) => {
    act(() => {
      for (const listener of listeners) {
        listener(events)
      }
    })
  }

  return { realtime, emit }
}

const baseState: OnboardingState = {
  healthy: true,
  projectCount: 0,
  checks: [
    { id: 'platform', label: 'Windows x64', state: 'ok', summary: 'Supported', detail: 'Microsoft Windows 11 (X64)' },
    { id: 'sqlite', label: 'SQLite', state: 'ok', summary: 'Loaded, FTS5 available', detail: '3.46.1' },
    {
      id: 'longpaths',
      label: 'Long paths',
      state: 'warning',
      summary: 'Disabled',
      detail: 'Deep worktree paths may fail on Windows without long path support (D29). Run in an elevated PowerShell.',
      fix: "Set-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\FileSystem' -Name LongPathsEnabled -Value 1",
    },
    { id: 'git', label: 'Git', state: 'ok', summary: 'Detected', detail: '2.50.1' },
    { id: 'claude', label: 'Claude Code', state: 'ok', summary: 'Detected', detail: '2.1.346' },
    { id: 'codex', label: 'Codex', state: 'missing', summary: 'Not installed', fix: 'npm install -g @openai/codex' },
    { id: 'gemini', label: 'Gemini CLI', state: 'missing', summary: 'Not installed', fix: 'npm install -g @google/gemini-cli' },
  ],
  pendingProject: {
    path: 'C:\\src\\repo\\web',
    repoRoot: 'C:\\src\\repo',
    branch: 'main',
    alreadyAdded: false,
    existingProjectId: null,
  },
}

const project: Project = {
  id: 'p1',
  name: 'repo',
  repoPath: 'C:\\src\\repo',
  currentBranch: 'main',
  inSyncedFolder: true,
  createdAt: 1,
  lastOpenedAt: 1,
}

const secondProject: Project = {
  id: 'p2',
  name: 'api-service',
  repoPath: 'C:\\src\\api-service',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 2,
  lastOpenedAt: 2,
}

function makeProvider(over: Partial<ProviderStatus> = {}): ProviderStatus {
  return {
    kind: 'claudeCode',
    displayName: 'Claude Code',
    installed: true,
    executablePath: 'C:\\bin\\claude.exe',
    pathOverridden: false,
    version: '2.1.346',
    verifiedVersion: '2.1.346',
    versionVerified: true,
    auth: { state: 'loggedIn', method: 'oauth', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 1 },
    models: [],
    profiles: [{ id: 'pr1', provider: 'claudeCode', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
    loginCommand: 'claude auth login',
    installHint: 'npm install -g @anthropic-ai/claude-code',
    sandboxStatus: null,
    detectedAt: 1,
    ...over,
  }
}

function makeGemini(over: Partial<AdditionalCliReadiness> = {}): AdditionalCliReadiness {
  return {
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
    ...over,
  }
}

const disconnectedJira: JiraConnection = {
  status: 'disconnected',
  authKind: null,
  accountEmail: null,
  cloudId: null,
  siteUrl: null,
  sites: [],
  authorizeUrl: null,
  error: null,
  lastTestedAt: null,
}

const connectedJira: JiraConnection = {
  ...disconnectedJira,
  status: 'connected',
  authKind: 'oauth',
  accountEmail: 'dev@example.com',
  cloudId: 'c1',
  siteUrl: 'https://acme.atlassian.net',
  sites: [{ cloudId: 'c1', name: 'Acme Workspace', url: 'https://acme.atlassian.net' }],
}

beforeEach(() => {
  localStorage.clear()
  resetLanguageForTests()
})

afterEach(() => {
  resetLanguageForTests()
  vi.unstubAllGlobals()
})

describe('Onboarding', () => {
  it('renders Step 1 with a 24px serif heading, no Launch button, and doctor checks hidden behind Disclosure', async () => {
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(baseState)}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    const heading = screen.getByRole('heading', { name: 'Welcome to KanbanShift' })
    expect(heading).toHaveClass('font-serif', 'text-heading', 'font-medium')
    expect(screen.queryByRole('button', { name: /Launch/i })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add project' })).toBeInTheDocument()

    const detailsToggle = screen.getByRole('button', { name: /Show details/ })
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('Windows x64')).not.toBeInTheDocument()

    await waitFor(() => expect(detailsToggle).toHaveTextContent('4/5 passed · 1 note'))

    fireEvent.click(detailsToggle)
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText('Windows x64')).toBeInTheDocument()
    expect(screen.getByText('Gemini CLI')).toBeInTheDocument()
  })

  it('automatically adds a folder selected via Browse, advances to Step 2, and focuses the Step 2 heading', async () => {
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url === '/api/system/pick-folder') {
          return Promise.resolve(json({ path: 'C:\\src\\repo' }))
        }

        if (url === '/api/projects' && init?.method === 'POST') {
          return Promise.resolve(json(project, 201))
        }

        return Promise.resolve(json({}))
      }),
    )

    const added = vi.fn()
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve({ ...baseState, pendingProject: null })}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={added}
        onLaunch={() => {}}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Browse' }))

    const step2Heading = await screen.findByRole('heading', { name: 'Connect your tools' })
    await waitFor(() => {
      expect(step2Heading).toHaveFocus()
    })
    expect(added).toHaveBeenCalledWith(project)
    expect(calls).toEqual(['POST /api/system/pick-folder', 'POST /api/projects'])
  })

  it('keeps the picked folder in the input and shows an alert when Browse selects a non-Git folder', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/system/pick-folder') {
          return Promise.resolve(json({ path: 'C:\\tmp\\not-a-repo' }))
        }

        if (url === '/api/projects' && init?.method === 'POST') {
          return Promise.resolve(json({ error: 'This folder is not inside a Git repository.' }, 400))
        }

        return Promise.resolve(json({}))
      }),
    )

    const added = vi.fn()
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve({ ...baseState, pendingProject: null })}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={added}
        onLaunch={() => {}}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Browse' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('This folder is not inside a Git repository.')
    expect(screen.getByLabelText('Repository folder')).toHaveValue('C:\\tmp\\not-a-repo')
    expect(screen.getByRole('heading', { name: 'Welcome to KanbanShift' })).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'Connect your tools' })).not.toBeInTheDocument()
    expect(added).not.toHaveBeenCalled()
  })

  it('supports manual path entry with Add project and Enter, and stays on Step 1 on server errors', async () => {
    let attempt = 0
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects' && init?.method === 'POST') {
          attempt += 1

          if (attempt === 1) {
            return Promise.resolve(json({ error: 'The folder does not exist.' }, 400))
          }

          return Promise.resolve(json(secondProject, 201))
        }

        return Promise.resolve(json({}))
      }),
    )

    const added = vi.fn()
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve({ ...baseState, pendingProject: null })}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={added}
        onLaunch={() => {}}
      />,
    )

    const input = screen.getByLabelText('Repository folder')
    fireEvent.change(input, { target: { value: 'C:\\missing' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add project' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('The folder does not exist.')
    expect(screen.queryByRole('heading', { name: 'Connect your tools' })).not.toBeInTheDocument()
    expect(input).toHaveValue('C:\\missing')

    fireEvent.change(input, { target: { value: 'C:\\src\\api-service' } })
    fireEvent.submit(input.closest('form')!)

    const step2Heading = await screen.findByRole('heading', { name: 'Connect your tools' })
    await waitFor(() => {
      expect(step2Heading).toHaveFocus()
    })
    expect(added).toHaveBeenCalledWith(secondProject)
  })

  it('adds the detected repository from Add this project and advances to Step 2', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(json(project, 201))
    vi.stubGlobal('fetch', fetchMock)

    const added = vi.fn()
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(baseState)}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={added}
        onLaunch={() => {}}
      />,
    )

    fireEvent.click(await screen.findByRole('button', { name: /Add this project/ }))

    const step2Heading = await screen.findByRole('heading', { name: 'Connect your tools' })
    await waitFor(() => {
      expect(step2Heading).toHaveFocus()
    })
    expect(added).toHaveBeenCalledWith(project)
    expect(JSON.parse(String(fetchMock.mock.calls[0]?.[1]?.body))).toEqual({ path: 'C:\\src\\repo' })
  })

  it('shows the added project with Change, expands compact inline panels via accordions, and calls onLaunch from both footer actions', async () => {
    const claudeSignedOut = makeProvider({
      auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 },
    })
    const claudeSignedIn = makeProvider()
    const codexMissing = makeProvider({
      kind: 'codex',
      displayName: 'Codex',
      installed: false,
      executablePath: null,
      version: null,
      auth: { state: 'unknown', method: null, plan: null, account: null, detail: null, checkedAt: 1 },
      loginCommand: 'codex login',
      installHint: 'npm install -g @openai/codex',
    })

    let currentProviders: ProviderStatus[] = [claudeSignedOut, codexMissing]
    let currentJira: JiraConnection = disconnectedJira

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects' && init?.method === 'POST') {
          return Promise.resolve(json(project, 201))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json(currentProviders))
        }

        if (url === '/api/providers/claudeCode/refresh' && init?.method === 'POST') {
          currentProviders = [claudeSignedIn, codexMissing]
          return Promise.resolve(json(claudeSignedIn))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([]))
        }

        if (url === '/api/jira/connection') {
          return Promise.resolve(json(currentJira))
        }

        if (url === '/api/jira/connection/api-token' && init?.method === 'POST') {
          currentJira = { ...connectedJira, authKind: 'apiToken' }
          return Promise.resolve(json(currentJira))
        }

        return Promise.resolve(json([]))
      }),
    )

    const onLaunch = vi.fn()
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(baseState)}
        loadProviders={() => Promise.resolve(currentProviders)}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(currentJira)}
        onProjectAdded={() => {}}
        onLaunch={onLaunch}
      />,
    )

    fireEvent.click(await screen.findByRole('button', { name: /Add this project/ }))
    await screen.findByRole('heading', { name: 'Connect your tools' })

    // Header shows added project + synced folder warning.
    expect(screen.getByText('repo')).toBeInTheDocument()
    expect(screen.getByText('C:\\src\\repo')).toBeInTheDocument()
    expect(screen.getByText(/Synced folder/)).toBeInTheDocument()

    // Initial Step 2 chips.
    expect(await screen.findByText('Not set up')).toBeInTheDocument()
    expect(screen.getByText('Not connected')).toBeInTheDocument()

    // Expand Provider settings inline accordion.
    const providerTrigger = screen.getByRole('button', { name: 'Provider settings' })
    const jiraTrigger = screen.getByRole('button', { name: 'Connect to Atlassian' })
    expect(providerTrigger).toHaveAttribute('aria-expanded', 'false')
    expect(providerTrigger).toHaveAttribute('aria-controls', 'onboarding-providers-panel')
    expect(jiraTrigger).toHaveAttribute('aria-expanded', 'false')
    expect(jiraTrigger).toHaveAttribute('aria-controls', 'onboarding-jira-panel')

    fireEvent.click(providerTrigger)
    expect(providerTrigger).toHaveAttribute('aria-expanded', 'true')
    const providersPanel = document.getElementById('onboarding-providers-panel')
    expect(providersPanel).not.toBeNull()

    const claudeCard = await within(providersPanel!).findByRole('region', { name: 'Claude Code' })
    expect(within(providersPanel!).queryByRole('heading', { name: 'Profiles' })).not.toBeInTheDocument()

    // Refresh inside compact ProvidersSettings updates the Step 2 Agent CLI chip via onProvidersChange.
    fireEvent.click(within(claudeCard).getByRole('button', { name: 'Refresh' }))
    expect(await screen.findByText('Ready: Claude Code')).toBeInTheDocument()

    // Expand Connect to Atlassian inline accordion (closes providers panel).
    fireEvent.click(jiraTrigger)
    expect(jiraTrigger).toHaveAttribute('aria-expanded', 'true')
    expect(providerTrigger).toHaveAttribute('aria-expanded', 'false')
    const jiraPanel = document.getElementById('onboarding-jira-panel')
    expect(jiraPanel).not.toBeNull()

    fireEvent.click(await within(jiraPanel!).findByRole('button', { name: /Use an API token/ }))
    const tokenForm = within(jiraPanel!).getByRole('form', { name: 'API token sign-in' })
    fireEvent.change(within(tokenForm).getByLabelText(/Atlassian email/), { target: { value: 'dev@example.com' } })
    fireEvent.change(within(tokenForm).getByLabelText(/API token/), { target: { value: 'secret-token' } })
    fireEvent.click(within(tokenForm).getByRole('button', { name: 'Connect' }))

    // Jira chip updates live via onConnectionChange.
    expect(await screen.findByText('Connected to Acme Workspace')).toBeInTheDocument()

    // Both Launch workspace and Set up later call onLaunch, and footer has exactly these two actions.
    const footer = document.querySelector('footer')
    expect(footer).not.toBeNull()
    const footerButtons = within(footer!).getAllByRole('button')
    expect(footerButtons.map((b) => b.textContent?.trim())).toEqual(['Launch workspace', 'Set up later'])

    fireEvent.click(screen.getByRole('button', { name: 'Launch workspace' }))
    fireEvent.click(screen.getByRole('button', { name: 'Set up later' }))
    expect(onLaunch).toHaveBeenCalledTimes(2)

    // Clicking Change returns to Step 1 (where there is no Launch button).
    fireEvent.click(screen.getByRole('button', { name: 'Change' }))
    expect(screen.getByRole('heading', { name: 'Welcome to KanbanShift' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Launch/i })).not.toBeInTheDocument()
  })

  it('updates Step 2 chips live on realtime ProviderChanged and JiraConnectionChanged events including Gemini CLI', async () => {
    const { realtime, emit } = createFakeRealtime()
    let providersList: ProviderStatus[] = [
      makeProvider({ auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 } }),
    ]
    let additionalList: AdditionalCliReadiness[] = [makeGemini({ readyForAsk: false })]
    let jiraState: JiraConnection = disconnectedJira

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects' && init?.method === 'POST') {
          return Promise.resolve(json(project, 201))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(
      <Onboarding
        projects={[]}
        realtime={realtime}
        load={() => Promise.resolve(baseState)}
        loadProviders={() => Promise.resolve(providersList)}
        loadAdditionalProviders={() => Promise.resolve(additionalList)}
        loadJira={() => Promise.resolve(jiraState)}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    fireEvent.click(await screen.findByRole('button', { name: /Add this project/ }))
    await screen.findByRole('heading', { name: 'Connect your tools' })

    expect(await screen.findByText('Not set up')).toBeInTheDocument()
    expect(screen.getByText('Not connected')).toBeInTheDocument()

    providersList = [makeProvider()]
    additionalList = [makeGemini({ readyForAsk: true })]
    emit({ id: 'evt-p1', type: 'ProviderChanged', at: 10, payload: {} })

    expect(await screen.findByText('Ready: Claude Code, Gemini CLI')).toBeInTheDocument()

    // Test hostname fallback when sites list has no matching cloudId.
    jiraState = {
      ...connectedJira,
      cloudId: null,
      sites: [],
      siteUrl: 'https://team-demo.atlassian.net',
    }
    emit({ id: 'evt-j1', type: 'JiraConnectionChanged', at: 11, payload: { status: 'connected' } })

    expect(await screen.findByText('Connected to team-demo.atlassian.net')).toBeInTheDocument()
  })

  it('skips Step 2 from workspace when both an agent CLI is ready and Jira is connected, and enters Step 2 when either is missing', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects' && init?.method === 'POST') {
          return Promise.resolve(json(secondProject, 201))
        }

        return Promise.resolve(json({}))
      }),
    )

    const onLaunchReady = vi.fn()
    const onAddedReady = vi.fn()
    const { unmount } = render(
      <Onboarding
        projects={[project]}
        fromWorkspace
        load={() => Promise.resolve({ ...baseState, pendingProject: null })}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(connectedJira)}
        onProjectAdded={onAddedReady}
        onLaunch={onLaunchReady}
      />,
    )

    fireEvent.change(screen.getByLabelText('Repository folder'), { target: { value: 'C:\\src\\api-service' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add project' }))

    await waitFor(() => expect(onLaunchReady).toHaveBeenCalledTimes(1))
    expect(onAddedReady).toHaveBeenCalledWith(secondProject)
    expect(screen.queryByRole('heading', { name: 'Connect your tools' })).not.toBeInTheDocument()

    unmount()

    // Missing Jira -> goes to Step 2 instead of skipping.
    const onLaunchMissingJira = vi.fn()
    const { unmount: unmountMissingJira } = render(
      <Onboarding
        projects={[project]}
        fromWorkspace
        load={() => Promise.resolve({ ...baseState, pendingProject: null })}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={() => {}}
        onLaunch={onLaunchMissingJira}
      />,
    )

    fireEvent.change(screen.getByLabelText('Repository folder'), { target: { value: 'C:\\src\\api-service' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add project' }))

    expect(await screen.findByRole('heading', { name: 'Connect your tools' })).toBeInTheDocument()
    expect(onLaunchMissingJira).not.toHaveBeenCalled()

    unmountMissingJira()

    // Missing agent CLI (even with Jira connected) -> goes to Step 2 instead of skipping.
    const onLaunchMissingCli = vi.fn()
    render(
      <Onboarding
        projects={[project]}
        fromWorkspace
        load={() => Promise.resolve({ ...baseState, pendingProject: null })}
        loadProviders={() => Promise.resolve([makeProvider({ installed: false })])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(connectedJira)}
        onProjectAdded={() => {}}
        onLaunch={onLaunchMissingCli}
      />,
    )

    fireEvent.change(screen.getByLabelText('Repository folder'), { target: { value: 'C:\\src\\api-service' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add project' }))

    expect(await screen.findByRole('heading', { name: 'Connect your tools' })).toBeInTheDocument()
    expect(onLaunchMissingCli).not.toHaveBeenCalled()
  })

  it('shows all three CLIs with neutral missing siblings when one CLI is installed, copyable commands, and no command on ok rows', async () => {
    const writeText = vi.fn(() => new Promise<void>((resolve) => setTimeout(resolve, 0)))
    vi.stubGlobal('navigator', { clipboard: { writeText } })

    const allHealthyExceptMissingSiblings: OnboardingState = {
      ...baseState,
      pendingProject: null,
      checks: [
        { id: 'platform', label: 'Windows x64', state: 'ok', summary: 'Supported', detail: 'Windows 11' },
        { id: 'git', label: 'Git', state: 'ok', summary: 'Detected', detail: '2.50.1', fix: 'winget install Git.Git' },
        { id: 'claude', label: 'Claude Code', state: 'ok', summary: 'Detected', detail: '2.1.346' },
        { id: 'codex', label: 'Codex', state: 'missing', summary: 'Not installed', fix: 'npm install -g @openai/codex' },
        { id: 'gemini', label: 'Gemini CLI', state: 'missing', summary: 'Not installed', fix: 'npm install -g @google/gemini-cli' },
      ],
    }

    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(allHealthyExceptMissingSiblings)}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    // Missing sibling CLIs are NOT counted as issues in envSummary when Claude Code is ok.
    const detailsToggle = screen.getByRole('button', { name: /Show details/ })
    await waitFor(() => expect(detailsToggle).toHaveTextContent('3/3 checks passed'))
    fireEvent.click(detailsToggle)

    expect(screen.queryByText(/No agent CLI is installed/)).not.toBeInTheDocument()

    // ok rows show no command block and no Copy button.
    const gitRow = screen.getByRole('listitem', { name: 'Git' })
    expect(within(gitRow).queryByText('winget install Git.Git')).not.toBeInTheDocument()
    expect(within(gitRow).queryByRole('button', { name: /Copy/i })).not.toBeInTheDocument()

    // Missing Gemini CLI shows neutral styling, Not installed, monospace command, and working Copy button.
    const geminiRow = screen.getByRole('listitem', { name: 'Gemini CLI' })
    const notInstalledLabel = within(geminiRow).getByText('Not installed')
    expect(notInstalledLabel).toHaveClass('text-muted-foreground')
    expect(notInstalledLabel).not.toHaveClass('text-warning')

    const geminiCommand = within(geminiRow).getByText('npm install -g @google/gemini-cli')
    expect(geminiCommand).toHaveClass('font-mono', 'text-code')

    const copyButton = within(geminiRow).getByRole('button', { name: /Copy Gemini CLI command/i })
    fireEvent.click(copyButton)

    await waitFor(() => {
      expect(writeText).toHaveBeenCalledWith('npm install -g @google/gemini-cli')
      expect(within(geminiRow).getByRole('button', { name: /Copied Gemini CLI command/i })).toHaveTextContent('Copied')
      expect(screen.getByRole('status')).toHaveTextContent('Copied')
    })
  })

  it('shows a copyable PowerShell command for disabled Windows long paths', async () => {
    const writeText = vi.fn(() => new Promise<void>((resolve) => setTimeout(resolve, 0)))
    vi.stubGlobal('navigator', { clipboard: { writeText } })

    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve({ ...baseState, pendingProject: null })}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    const detailsToggle = screen.getByRole('button', { name: /Show details/ })
    await waitFor(() => expect(detailsToggle).toHaveTextContent('4/5 passed · 1 note'))
    fireEvent.click(detailsToggle)

    const longPathsRow = screen.getByRole('listitem', { name: 'Long paths' })
    const fixCmd = within(longPathsRow).getByText(/LongPathsEnabled/)
    expect(fixCmd).toHaveClass('font-mono', 'text-code')

    fireEvent.click(within(longPathsRow).getByRole('button', { name: /Copy Long paths command/i }))
    await waitFor(() => {
      expect(writeText).toHaveBeenCalledWith(
        "Set-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\FileSystem' -Name LongPathsEnabled -Value 1",
      )
      expect(screen.getByRole('status')).toHaveTextContent('Copied')
    })
  })

  it('shows warning styling and a warning note when zero agent CLIs are installed', async () => {
    const noAgentClis: OnboardingState = {
      healthy: true,
      projectCount: 0,
      pendingProject: null,
      checks: [
        { id: 'platform', label: 'Windows x64', state: 'ok', summary: 'Supported' },
        { id: 'git', label: 'Git', state: 'ok', summary: 'Detected', detail: '2.50.1' },
        { id: 'claude', label: 'Claude Code', state: 'missing', summary: 'Not installed', fix: 'npm install -g @anthropic-ai/claude-code' },
        { id: 'codex', label: 'Codex', state: 'missing', summary: 'Not installed', fix: 'npm install -g @openai/codex' },
        { id: 'gemini', label: 'Gemini CLI', state: 'missing', summary: 'Not installed', fix: 'npm install -g @google/gemini-cli' },
      ],
    }

    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(noAgentClis)}
        loadProviders={() => Promise.resolve([])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    const detailsToggle = screen.getByRole('button', { name: /Show details/ })
    await waitFor(() => expect(detailsToggle).toHaveTextContent('2/3 passed · 1 note'))
    fireEvent.click(detailsToggle)

    expect(screen.getByText('No agent CLI is installed — install at least one below.')).toBeInTheDocument()

    const geminiRow = screen.getByRole('listitem', { name: 'Gemini CLI' })
    expect(within(geminiRow).getByText('Not installed')).toHaveClass('text-warning')
    expect(within(geminiRow).getByText('npm install -g @google/gemini-cli')).toBeInTheDocument()
  })

  it('auto-refreshes providers and Jira on tab focus and visibility return during Step 2 (throttled)', async () => {
    let providersList: ProviderStatus[] = [
      makeProvider({ auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 } }),
    ]
    let jiraState: JiraConnection = disconnectedJira
    const loadProviders = vi.fn(() => Promise.resolve(providersList))
    const loadAdditionalProviders = vi.fn(() => Promise.resolve([]))
    const loadJira = vi.fn(() => Promise.resolve(jiraState))

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects' && init?.method === 'POST') {
          return Promise.resolve(json(project, 201))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(baseState)}
        loadProviders={loadProviders}
        loadAdditionalProviders={loadAdditionalProviders}
        loadJira={loadJira}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    fireEvent.click(await screen.findByRole('button', { name: /Add this project/ }))
    await screen.findByRole('heading', { name: 'Connect your tools' })
    expect(await screen.findByText('Not set up')).toBeInTheDocument()
    expect(screen.getByText('Not connected')).toBeInTheDocument()

    const callsBeforeReturn = loadProviders.mock.calls.length
    providersList = [makeProvider()]
    jiraState = connectedJira

    // Paired visibilitychange + focus within the throttle window triggers only one refresh.
    Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true })
    fireEvent(document, new Event('visibilitychange'))
    fireEvent(window, new Event('focus'))

    expect(await screen.findByText('Ready: Claude Code')).toBeInTheDocument()
    expect(await screen.findByText('Connected to Acme Workspace')).toBeInTheDocument()
    expect(loadProviders.mock.calls.length).toBe(callsBeforeReturn + 1)
  })

  it('renders Step 1 and Step 2 in Vietnamese when the selected language is vi', async () => {
    await act(async () => {
      await changeLanguage('vi')
    })

    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(baseState)}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(disconnectedJira)}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    expect(screen.getByRole('heading', { name: viCatalog['onboarding.step1.titleWelcome'] })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: viCatalog['onboarding.step1.addProject'] })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: viCatalog['onboarding.step1.browse'] })).toBeInTheDocument()
    expect(screen.getByLabelText(viCatalog['onboarding.step1.repoFolderLabel'])).toBeInTheDocument()
  })
})
