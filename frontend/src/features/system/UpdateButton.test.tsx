import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { DesktopUpdate, KanbanShiftDesktop, UpdateMode } from '../../lib/desktop'
import { UpdatesSettings } from '../settings/UpdatesSettings'
import { UpdateButton } from './UpdateButton'
import { resetDesktopUpdate } from './useDesktopUpdate'

const URL = 'https://github.com/Dattrong0512/kanban-shift/releases/tag/v0.11.0'
const FOUND = { version: '0.11.0', url: URL }
const AVAILABLE: DesktopUpdate = { state: 'available', ...FOUND, manual: false }

let listener: (update: DesktopUpdate) => void
let current: DesktopUpdate
const checkForUpdate = vi.fn(async () => current)
const installUpdate = vi.fn(async (): Promise<DesktopUpdate> => ({ state: 'waiting', ...FOUND, busy: ['SHOP-1: Implement'] }))
const cancelUpdate = vi.fn(async () => current)
const setUpdateMode = vi.fn(async (mode: UpdateMode) => mode)

/** The page asks for the state once when it opens. */
const show = async (page: React.ReactElement, update: DesktopUpdate) => {
  current = update
  return act(async () => render(page))
}
const tell = (update: DesktopUpdate) =>
  act(async () => {
    current = update
    listener(update)
  })
const open = () => {
  fireEvent.click(screen.getByRole('button'))
  return screen.getByRole('dialog', { name: 'Update' })
}

beforeEach(() => {
  localStorage.clear()
  resetDesktopUpdate()
  window.kanbanshiftDesktop = {
    platform: 'win32',
    version: '0.10.0',
    getUpdate: async () => current,
    getUpdateMode: async () => 'check',
    checkForUpdate,
    installUpdate,
    cancelUpdate,
    setUpdateMode,
    onUpdate: (next: typeof listener) => ((listener = next), () => undefined),
  } as unknown as KanbanShiftDesktop
})

afterEach(() => {
  delete window.kanbanshiftDesktop
  vi.useRealTimers()
  vi.clearAllMocks()
})

describe('UpdateButton', () => {
  it('shows a check shortcut on desktop and stays hidden in a browser', async () => {
    const { unmount } = await show(<UpdateButton />, { state: 'none' })
    expect(screen.getByRole('button', { name: 'Check for updates' })).toBeInTheDocument()
    expect(open()).toHaveTextContent('KanbanShift is up to date.')
    expect(checkForUpdate).toHaveBeenCalledOnce()
    unmount()

    delete window.kanbanshiftDesktop
    await show(<UpdateButton />, AVAILABLE)
    expect(screen.queryByRole('button')).toBeNull()
  })

  it('offers the changelog, Later and Update & Restart, and names the work it waits for', async () => {
    await show(<UpdateButton />, AVAILABLE)
    expect(screen.getByRole('button', { name: 'Update available' })).toBeInTheDocument()
    const notice = open()
    expect(within(notice).getByRole('link', { name: 'View changelog' })).toHaveAttribute('href', URL)
    expect(within(notice).getByRole('button', { name: 'Later' })).toBeInTheDocument()
    expect(installUpdate).not.toHaveBeenCalled()

    await act(async () => fireEvent.click(within(notice).getByRole('button', { name: 'Update & Restart' })))
    expect(installUpdate).toHaveBeenCalledOnce()
    expect(within(notice).getByRole('status')).toHaveTextContent('SHOP-1: Implement')
    expect(within(notice).queryByRole('button', { name: 'Update & Restart' })).toBeNull()
    expect(screen.getByRole('button', { name: 'Update waits' })).toBeInTheDocument()

    current = { state: 'ready', ...FOUND }
    await act(async () => fireEvent.click(within(notice).getByRole('button', { name: 'Later' })))
    expect(cancelUpdate).toHaveBeenCalledOnce()
    expect(screen.getByRole('button', { name: 'Check for updates' })).toBeInTheDocument()
  })

  it('stays quiet for a day after Later, but not about a newer version', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    await show(<UpdateButton />, AVAILABLE)
    const notice = open()
    await act(async () => fireEvent.click(within(notice).getByRole('button', { name: 'Later' })))
    await tell({ ...AVAILABLE })
    expect(screen.getByRole('button', { name: 'Check for updates' })).toBeInTheDocument()

    await tell({ ...AVAILABLE, version: '0.12.0' })
    expect(screen.getByRole('button', { name: 'Update available' })).toBeInTheDocument()

    await tell({ ...AVAILABLE })
    expect(screen.getByRole('button', { name: 'Check for updates' })).toBeInTheDocument()
    vi.setSystemTime(Date.now() + 24 * 60 * 60 * 1000 + 1)
    await tell({ ...AVAILABLE })
    expect(screen.getByRole('button', { name: 'Update available' })).toBeInTheDocument()
  })

  it('shows the download, and only a link when this copy cannot replace itself', async () => {
    await show(<UpdateButton />, { state: 'downloading', ...FOUND, percent: 42 })
    expect(screen.getByRole('button', { name: 'Updating 42%' })).toBeInTheDocument()

    await tell({ ...AVAILABLE, manual: true })
    const notice = open()
    expect(within(notice).getByRole('link', { name: 'Download' })).toHaveAttribute('href', URL)
    expect(within(notice).queryByRole('button', { name: 'Update & Restart' })).toBeNull()
  })

  it('tells why an update failed, looks again on request, and closes with Escape', async () => {
    await show(<UpdateButton />, { state: 'failed', message: 'No connection.' })
    const notice = open()
    expect(within(notice).getByRole('alert')).toHaveTextContent('No connection.')
    await act(async () => fireEvent.click(within(notice).getByRole('button', { name: 'Try again' })))
    expect(checkForUpdate).toHaveBeenCalledOnce()

    fireEvent.keyDown(window, { key: 'Escape' })
    expect(screen.queryByRole('dialog')).toBeNull()
    expect(screen.getByRole('button')).toHaveFocus()
  })
})

describe('UpdatesSettings', () => {
  it('starts with Check, saves another mode, and checks and installs on request', async () => {
    await show(<UpdatesSettings />, { state: 'none' })
    expect(screen.getAllByRole('radio').map((radio) => radio.getAttribute('aria-label'))).toEqual(['Check', 'Install', 'Off'])
    expect(screen.getByRole('radio', { name: 'Check' })).toBeChecked()
    expect(screen.getByText('Version 0.10.0')).toBeInTheDocument()

    await act(async () => fireEvent.click(screen.getByRole('radio', { name: 'Install' })))
    expect(setUpdateMode).toHaveBeenCalledWith('install')
    expect(screen.getByRole('radio', { name: 'Install' })).toBeChecked()

    current = AVAILABLE
    await act(async () => fireEvent.click(screen.getByRole('button', { name: 'Check now' })))
    expect(screen.getByRole('status')).toHaveTextContent('0.11.0 is available.')
    await act(async () => fireEvent.click(screen.getByRole('button', { name: 'Update & Restart' })))
    expect(screen.getByRole('status')).toHaveTextContent('0.11.0 waits for SHOP-1: Implement.')
  })

  it('sends a browser to KanbanShift Desktop', async () => {
    delete window.kanbanshiftDesktop
    await show(<UpdatesSettings />, { state: 'none' })
    expect(screen.queryByRole('radio')).toBeNull()
    expect(screen.getByText(/Open its window/)).toBeInTheDocument()
  })
})
