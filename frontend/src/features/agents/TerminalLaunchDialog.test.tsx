import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProviderStatus } from '../providers/providerApi'
import { TerminalLaunchDialog } from './TerminalLaunchDialog'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const providers: ProviderStatus[] = [
  {
    kind: 'claudeCode',
    displayName: 'Claude Code',
    installed: true,
    executablePath: 'claude',
    pathOverridden: false,
    version: '1.0.0',
    verifiedVersion: '1.0.0',
    versionVerified: true,
    auth: { state: 'loggedIn', method: 'subscription', plan: 'Max', account: 'dev', detail: null, checkedAt: 1 },
    models: [
      { id: 'sonnet', displayName: 'Sonnet 5.6', isDefault: true, efforts: ['low', 'medium', 'high'], defaultEffort: 'medium' },
      { id: 'opus', displayName: 'Opus 5.6', isDefault: false, efforts: ['high', 'max'], defaultEffort: 'high' },
    ],
    profiles: [],
    loginCommand: 'claude login',
    installHint: '',
    sandboxStatus: null,
    detectedAt: 1,
  },
  {
    kind: 'codex',
    displayName: 'Codex',
    installed: true,
    executablePath: 'codex',
    pathOverridden: false,
    version: '1.0.0',
    verifiedVersion: '1.0.0',
    versionVerified: true,
    auth: { state: 'loggedIn', method: 'subscription', plan: 'Plus', account: 'dev', detail: null, checkedAt: 1 },
    models: [{ id: 'gpt-6.2-sol', displayName: 'gpt-6.2-sol', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'medium' }],
    profiles: [],
    loginCommand: 'codex login',
    installHint: '',
    sandboxStatus: null,
    detectedAt: 1,
  },
]

describe('TerminalLaunchDialog', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('offers Claude permission modes (Default / Accept edits / Bypass permissions), Codex modes (Default / Full access), and ModelEffortPicker', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json(providers))))
    const onLaunch = vi.fn(async () => undefined)
    const onCancel = vi.fn()

    render(
      <TerminalLaunchDialog
        open
        ticketKey="SHOP-1054"
        defaultProvider="claudeCode"
        onCancel={onCancel}
        onLaunch={onLaunch}
      />,
    )

    expect(await screen.findByLabelText('Model')).toBeInTheDocument()
    expect(screen.getByLabelText('Reasoning')).toBeInTheDocument()

    // Claude permission modes.
    expect(screen.getByRole('radio', { name: /^Default/ })).toBeChecked()
    expect(screen.getByRole('radio', { name: /^Accept edits/ })).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /^Bypass permissions/ })).toBeInTheDocument()

    fireEvent.change(screen.getByLabelText('Model'), { target: { value: 'opus' } })
    fireEvent.change(screen.getByLabelText('Reasoning'), { target: { value: 'max' } })
    fireEvent.click(screen.getByRole('radio', { name: /^Accept edits/ }))

    fireEvent.click(screen.getByRole('button', { name: 'Open terminal' }))

    await waitFor(() =>
      expect(onLaunch).toHaveBeenCalledWith({
        provider: 'claudeCode',
        model: 'opus',
        effort: 'max',
        permissionMode: 'acceptEdits',
        role: 'code',
      }),
    )
    expect(onCancel).toHaveBeenCalledTimes(1)
  })

  it('prefills the last provider, model, effort and permissions for a new conversation', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json(providers))))
    const previous = { provider: 'claudeCode', model: 'opus', effort: 'max', permissionMode: 'acceptEdits', role: 'code' } as const
    render(<TerminalLaunchDialog open ticketKey="PROJ-1" defaultProvider="codex" previous={previous} onCancel={vi.fn()} onLaunch={vi.fn()} />)
    expect(await screen.findByLabelText('Model')).toHaveValue('opus')
    expect(screen.getByLabelText('Reasoning')).toHaveValue('max')
    expect(screen.getByRole('radio', { name: /^Accept edits/ })).toBeChecked()
  })

  it('preserves a read-only review without accidentally taking the writer lease', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json(providers))))
    const previous = { provider: 'codex', model: 'gpt-6.2-sol', effort: 'high', permissionMode: 'readOnly', role: 'review' } as const
    const onLaunch = vi.fn(async () => undefined)
    render(<TerminalLaunchDialog open ticketKey="PROJ-1" previous={previous} onCancel={vi.fn()} onLaunch={onLaunch} />)
    await screen.findByLabelText('Model')
    expect(screen.getByRole('radio', { name: /^Read only/ })).toBeChecked()
    fireEvent.click(screen.getByRole('button', { name: 'Open terminal' }))
    expect(onLaunch).toHaveBeenCalledWith(previous)
  })

  it('switches to Codex permission modes (Default / Full access) when Codex is selected', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json(providers))))
    const onLaunch = vi.fn(async () => undefined)

    render(
      <TerminalLaunchDialog
        open
        ticketKey="SHOP-1053"
        defaultProvider="claudeCode"
        onCancel={vi.fn()}
        onLaunch={onLaunch}
      />,
    )

    await screen.findByLabelText('Model')
    fireEvent.change(screen.getByLabelText('Provider'), { target: { value: 'codex' } })

    expect(screen.getByRole('radio', { name: /^Default/ })).toBeChecked()
    expect(screen.getByRole('radio', { name: /^Full access/ })).toBeInTheDocument()
    expect(screen.queryByRole('radio', { name: /^Accept edits/ })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('radio', { name: /^Full access/ }))
    fireEvent.change(screen.getByLabelText('Reasoning'), { target: { value: 'high' } })
    fireEvent.click(screen.getByRole('button', { name: 'Open terminal' }))

    await waitFor(() =>
      expect(onLaunch).toHaveBeenCalledWith({
        provider: 'codex',
        model: undefined,
        effort: 'high',
        permissionMode: 'fullAccess',
        role: 'code',
      }),
    )
  })
})
