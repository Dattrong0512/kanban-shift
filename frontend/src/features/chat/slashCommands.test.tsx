import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProviderStatus } from '../providers/providerApi'
import type { Workflow } from '../workflow/workflowApi'
import type { SlashCommand } from './chatApi'
import { ChatComposer } from './ChatComposer'
import { TicketChatPane } from './TicketChatPane'

function makeProvider(over: Partial<ProviderStatus> = {}): ProviderStatus {
  return {
    kind: 'claudeCode',
    displayName: 'Claude Code',
    installed: true,
    executablePath: 'claude.exe',
    pathOverridden: false,
    version: '2.1.352',
    verifiedVersion: '2.1.352',
    versionVerified: true,
    auth: {
      state: 'loggedIn',
      method: 'subscription',
      plan: 'max',
      account: 'dev@example.com',
      detail: null,
      checkedAt: 1,
    },
    models: [
      {
        id: 'claude-opus-5-6',
        displayName: 'Opus 5.6',
        isDefault: true,
        efforts: ['low', 'medium', 'high'],
        defaultEffort: 'high',
      },
    ],
    profiles: [],
    loginCommand: 'claude login',
    installHint: 'npm i -g @anthropic-ai/claude-code',
    sandboxStatus: null,
    detectedAt: 1,
    ...over,
  }
}

const CLAUDE_COMMANDS: SlashCommand[] = [
  { name: 'model', description: 'Switch provider, model or reasoning effort.', argumentHint: '[model]', source: 'builtIn', action: 'app', appAction: 'model' },
  { name: 'permissions', description: 'Change tool permission mode.', source: 'builtIn', action: 'app', appAction: 'permissions' },
  { name: 'compact', description: 'Summarize older messages.', source: 'builtIn', action: 'app', appAction: 'compact' },
  { name: 'clear', description: 'Start a fresh conversation.', source: 'builtIn', action: 'app', appAction: 'clear' },
  { name: 'context', description: 'Show context window usage.', source: 'builtIn', action: 'app', appAction: 'stats' },
  { name: 'diff', description: 'Open workspace file changes.', source: 'builtIn', action: 'app', appAction: 'diff' },
  { name: 'plan', description: 'Open the ticket plan.', source: 'builtIn', action: 'app', appAction: 'plan' },
  { name: 'init', description: 'Generate a CLAUDE.md guide.', source: 'builtIn', action: 'send' },
  { name: 'review', description: 'Review a pull request.', argumentHint: '[pr]', source: 'builtIn', action: 'terminal' },
]

const CODEX_COMMANDS: SlashCommand[] = [
  { name: 'approvals', description: 'Change approval mode.', source: 'builtIn', action: 'app', appAction: 'permissions' },
  { name: 'new', description: 'Start a new conversation.', source: 'builtIn', action: 'app', appAction: 'clear' },
  { name: 'review', description: 'Run interactive review.', source: 'builtIn', action: 'terminal' },
]

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('ChatComposer slash commands', () => {
  it.each(['claudeCode', 'codex', 'geminiCli'] as const)('applies a shared project skill to the next %s chat message', (provider) => {
    const onSend = vi.fn()
    const refresh = vi.fn()
    render(
      <ChatComposer
        ticketId="t1"
        sessionId="running-session"
        provider={provider}
        providers={[makeProvider({ kind: provider })]}
        slashCommands={[{ name: 'skill:build-check', description: 'Check the build.', source: 'skill', action: 'applySkill' }]}
        onOpenSlashCommands={refresh}
        model={null}
        effort={null}
        approvalMode="autoEdits"
        intent="changeCode"
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        tokenUsage={null}
        contextPercent={null}
        streaming={false}
        busy={false}
        onSend={onSend}
        onIntentChange={vi.fn()}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={vi.fn()}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    const input = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(input, { target: { value: '/skill:build' } })
    expect(refresh).toHaveBeenCalledTimes(1)
    expect(screen.getByRole('option')).toHaveTextContent('KanbanShift skill')
    fireEvent.keyDown(input, { key: 'Tab' })
    expect((input as HTMLTextAreaElement).value).toContain('kanbanshift_get_skill')
    expect(onSend).not.toHaveBeenCalled()

    fireEvent.change(input, { target: { value: '/skill:build-check Check this ticket' } })
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(onSend).toHaveBeenCalledWith(expect.stringMatching(/"build-check".*kanbanshift_get_skill[\s\S]*Check this ticket/))
  })

  it('opens an ARIA combobox/listbox on /, filters while typing, navigates with arrows, inserts with Tab, and closes on Esc', () => {
    const onSend = vi.fn()

    render(
      <ChatComposer
        ticketId="t1"
        sessionId="s1"
        provider="claudeCode"
        providers={[makeProvider()]}
        slashCommands={CLAUDE_COMMANDS}
        model="claude-opus-5-6"
        effort="high"
        approvalMode="autoEdits"
        intent="changeCode"
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        tokenUsage={null}
        contextPercent={null}
        streaming={false}
        busy={false}
        onSend={onSend}
        onIntentChange={vi.fn()}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={vi.fn()}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    const input = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(input, { target: { value: '/' } })

    const combobox = screen.getByRole('combobox', { name: 'Message to agent' })
    expect(combobox).toHaveAttribute('aria-expanded', 'true')
    const listbox = screen.getByRole('listbox', { name: 'Claude Code slash commands' })
    const options = within(listbox).getAllByRole('option')
    expect(options.length).toBe(CLAUDE_COMMANDS.length)
    expect(options[0]).toHaveAttribute('aria-selected', 'true')

    // ArrowDown moves selection to the second option; ArrowUp returns to the first.
    fireEvent.keyDown(combobox, { key: 'ArrowDown' })
    expect(options[1]).toHaveAttribute('aria-selected', 'true')
    expect(combobox).toHaveAttribute('aria-activedescendant', options[1]!.id)

    fireEvent.keyDown(combobox, { key: 'ArrowUp' })
    expect(options[0]).toHaveAttribute('aria-selected', 'true')

    // Filter while typing.
    fireEvent.change(combobox, { target: { value: '/in' } })
    const filtered = within(screen.getByRole('listbox')).getAllByRole('option')
    expect(filtered).toHaveLength(1)
    expect(filtered[0]).toHaveTextContent('/init')

    // Esc closes the list without clearing the input.
    fireEvent.keyDown(combobox, { key: 'Escape' })
    expect(screen.queryByRole('listbox')).not.toBeInTheDocument()
    expect(input).toHaveValue('/in')

    // Typing again reopens, and Tab inserts the command into the composer.
    fireEvent.change(input, { target: { value: '/ini' } })
    const comboboxAgain = screen.getByRole('combobox', { name: 'Message to agent' })
    fireEvent.keyDown(comboboxAgain, { key: 'Tab' })
    expect(screen.queryByRole('listbox')).not.toBeInTheDocument()
    expect(input).toHaveValue('/init ')

    // Pressing Enter sends the `send` command to the CLI as is.
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(onSend).toHaveBeenCalledWith('/init')
  })

  it('runs app commands, marks terminal commands In terminal without sending chat text, and sends unknown / text normally', () => {
    const onSend = vi.fn()
    const onFocusChanges = vi.fn()
    const onSlashAppAction = vi.fn()
    const onSlashTerminalCommand = vi.fn()

    render(
      <ChatComposer
        ticketId="t1"
        sessionId="s1"
        provider="claudeCode"
        providers={[makeProvider()]}
        slashCommands={CLAUDE_COMMANDS}
        model="claude-opus-5-6"
        effort="high"
        approvalMode="autoEdits"
        intent="changeCode"
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        tokenUsage={{ inputTokens: 100, outputTokens: 50, totalTokens: 150 }}
        contextPercent={12}
        streaming={false}
        busy={false}
        onSend={onSend}
        onIntentChange={vi.fn()}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={vi.fn()}
        onFocusChanges={onFocusChanges}
        onFocusTerminal={vi.fn()}
        onSlashAppAction={onSlashAppAction}
        onSlashTerminalCommand={onSlashTerminalCommand}
      />,
    )

    const input = screen.getByRole('textbox', { name: 'Message to agent' })

    // /model opens the model selector popover.
    fireEvent.change(input, { target: { value: '/mod' } })
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(screen.getByRole('dialog', { name: 'Model and reasoning' })).toBeInTheDocument()
    expect(onSend).not.toHaveBeenCalled()
    fireEvent.keyDown(document, { key: 'Escape' })

    // /permissions opens the permission popover.
    fireEvent.change(input, { target: { value: '/perm' } })
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(screen.getByRole('dialog', { name: 'Permission mode' })).toBeInTheDocument()
    fireEvent.keyDown(document, { key: 'Escape' })

    // /context opens the stats popover.
    fireEvent.change(input, { target: { value: '/ctx' } })
    fireEvent.change(input, { target: { value: '/context' } })
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(screen.getByRole('dialog', { name: 'Session statistics' })).toBeInTheDocument()
    fireEvent.keyDown(document, { key: 'Escape' })

    // /diff calls onFocusChanges; /plan, /compact, /clear call onSlashAppAction.
    fireEvent.change(input, { target: { value: '/diff' } })
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(onFocusChanges).toHaveBeenCalledTimes(1)

    fireEvent.change(input, { target: { value: '/plan' } })
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(onSlashAppAction).toHaveBeenCalledWith('plan')

    fireEvent.change(input, { target: { value: '/compact' } })
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(onSlashAppAction).toHaveBeenCalledWith('compact')

    fireEvent.change(input, { target: { value: '/clear' } })
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(onSlashAppAction).toHaveBeenCalledWith('clear')

    // /review is marked "In terminal" and never sent as chat text.
    fireEvent.change(input, { target: { value: '/rev' } })
    const reviewOption = screen.getByRole('option', { name: /review/i })
    expect(reviewOption).toHaveTextContent('In terminal')
    fireEvent.keyDown(screen.getByRole('combobox'), { key: 'Enter' })
    expect(onSlashTerminalCommand).toHaveBeenCalledWith(expect.objectContaining({ name: 'review', action: 'terminal' }))
    expect(onSend).not.toHaveBeenCalled()

    // Unmatched slash message is sent as normal text.
    fireEvent.change(input, { target: { value: '/does-not-exist arg' } })
    expect(screen.queryByRole('listbox')).not.toBeInTheDocument()
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(onSend).toHaveBeenCalledWith('/does-not-exist arg')
  })
})

describe('TicketChatPane slash command provider switching', () => {
  it('reloads slash commands when switching the Lead provider and opens terminal with notice for terminal-only commands', async () => {
    const claude = makeProvider({ kind: 'claudeCode', displayName: 'Claude Code' })
    const codex = makeProvider({
      kind: 'codex',
      displayName: 'Codex',
      models: [{ id: 'gpt-5.4', displayName: 'GPT-5.4', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'high' }],
    })

    let currentWorkflow: Workflow = {
      ticketId: 't-slash',
      projectId: 'p1',
      column: 'implement',
      substate: 'idle',
      reason: null,
      detail: null,
      revision: 1,
      budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
      workspacePath: 'C:/wt/PROJ-1',
      workspaceMode: 'worktree',
      branch: 'PROJ-1',
      codeProvider: 'claudeCode',
      codeModel: 'claude-opus-5-6',
      codeEffort: 'high',
      reviewProvider: null,
      steps: [],
      acceptanceCriteria: null,
      plan: null,
      reviews: [],
      tests: [],
      allowedActions: ['changeCode', 'changeScope'],
      lead: {
        selected: { provider: 'claudeCode', model: 'claude-opus-5-6', effort: 'high' },
        switches: [],
      },
    }

    const onFocusTerminal = vi.fn()
    const sendCalls: string[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([claude, codex]))
        }

        if (url.includes('/slash-commands')) {
          if (url.includes('provider=codex')) {
            return Promise.resolve(Response.json(CODEX_COMMANDS))
          }

          return Promise.resolve(Response.json(CLAUDE_COMMANDS))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-slash')) {
          return Promise.resolve(Response.json({ id: 't-slash', projectId: 'p1', issueKey: 'PROJ-1', title: 'Slash commands', acceptanceCriteria: [] }))
        }

        if (method === 'GET' && url.endsWith('/tickets/t-slash/workflow')) {
          return Promise.resolve(Response.json(currentWorkflow))
        }

        if (method === 'PUT' && url.endsWith('/tickets/t-slash/workflow/lead')) {
          currentWorkflow = {
            ...currentWorkflow,
            codeProvider: 'codex',
            codeModel: 'gpt-5.4',
            codeEffort: 'high',
            lead: {
              selected: { provider: 'codex', model: 'gpt-5.4', effort: 'high' },
              switches: [
                {
                  id: 'sw-1',
                  from: { provider: 'claudeCode', model: 'claude-opus-5-6', effort: 'high' },
                  to: { provider: 'codex', model: 'gpt-5.4', effort: 'high' },
                  status: 'pending',
                  detail: null,
                  createdAt: 1000,
                  settledAt: null,
                },
              ],
            },
          }
          return Promise.resolve(Response.json(currentWorkflow))
        }

        if (method === 'POST' && url.includes('/sessions')) {
          sendCalls.push(url)
          return Promise.resolve(Response.json({}))
        }

        if (url.endsWith('/tickets/t-slash/sessions')) {
          return Promise.resolve(Response.json([]))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-slash"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={onFocusTerminal}
      />,
    )

    const trigger = await screen.findByRole('button', { name: 'Model Opus 5.6, effort High' })
    const input = screen.getByRole('textbox', { name: 'Message to agent' })

    // Initially shows Claude commands.
    fireEvent.change(input, { target: { value: '/' } })
    await waitFor(() => expect(screen.getByRole('listbox', { name: 'Claude Code slash commands' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: /\/permissions/ })).toBeInTheDocument()
    fireEvent.change(input, { target: { value: '' } })

    // Switch Lead to Codex via the model selector (no confirmation dialog).
    fireEvent.click(trigger)
    const dialog = screen.getByRole('dialog', { name: 'Model and reasoning' })
    fireEvent.click(within(dialog).getByRole('radio', { name: 'Codex' }))
    fireEvent.click(within(dialog).getByRole('button', { name: 'Apply' }))

    await waitFor(() => expect(screen.getByRole('button', { name: 'Model GPT-5.4, effort High' })).toBeInTheDocument())
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()

    // Now typing / shows Codex commands (e.g. /approvals).
    fireEvent.change(input, { target: { value: '/' } })
    await waitFor(() => expect(screen.getByRole('listbox', { name: 'Codex slash commands' })).toBeInTheDocument())
    expect(screen.getByRole('option', { name: /\/approvals/ })).toBeInTheDocument()

    // Choosing /review opens the terminal and shows the command notice without sending chat text.
    fireEvent.mouseDown(screen.getByRole('option', { name: /\/review/ }))
    expect(onFocusTerminal).toHaveBeenCalledTimes(1)
    expect(await screen.findByTestId('chat-notice')).toHaveTextContent('Run /review in the terminal.')
    expect(sendCalls).toHaveLength(0)
  })
})
