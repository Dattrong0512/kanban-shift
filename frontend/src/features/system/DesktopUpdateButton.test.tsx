import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { DesktopUpdate, KanbanShiftDesktop } from '../../lib/desktop'
import { DesktopUpdateButton } from './DesktopUpdateButton'
import { resetDesktopUpdate } from './useDesktopUpdate'

let listener: (update: DesktopUpdate) => void
const checkForUpdate = vi.fn(async (): Promise<DesktopUpdate> => ({ state: 'none' }))
const installUpdate = vi.fn(async () => ({ installing: true, busy: [] as string[] }))

/** The app asks for the state once when the button appears. */
const show = () => act(async () => void render(<DesktopUpdateButton />))
const tell = (update: DesktopUpdate) => act(async () => listener(update))

beforeEach(() => {
  resetDesktopUpdate()
  window.kanbanshiftDesktop = {
    getUpdate: async () => ({ state: 'none' }),
    checkForUpdate,
    installUpdate,
    onUpdate: (next: typeof listener) => ((listener = next), () => undefined),
  } as unknown as KanbanShiftDesktop
})

afterEach(() => {
  delete window.kanbanshiftDesktop
  vi.clearAllMocks()
})

describe('DesktopUpdateButton', () => {
  it('is hidden without an update and shows the download', async () => {
    await show()
    await tell({ state: 'none' })
    expect(screen.queryByRole('button')).toBeNull()

    await tell({ state: 'downloading', version: '0.11.0', percent: 42 })
    expect(screen.getByRole('button')).toHaveTextContent('42%')
    expect(screen.getByRole('button')).toBeDisabled()
  })

  it('installs only on a click, and names the steps it waits for', async () => {
    installUpdate.mockResolvedValueOnce({ installing: false, busy: ['SHOP-1 Implement'] })
    await show()
    await tell({ state: 'ready', version: '0.11.0', url: '' })
    expect(installUpdate).not.toHaveBeenCalled()

    fireEvent.click(screen.getByRole('button', { name: /Restart to update/ }))
    expect(await screen.findByRole('alert')).toHaveTextContent('SHOP-1 Implement')

    fireEvent.click(screen.getByRole('button', { name: 'Later' }))
    expect(screen.queryByRole('alert')).toBeNull()
    expect(installUpdate).toHaveBeenCalledOnce()
  })

  it('looks again after a failure', async () => {
    await show()
    await tell({ state: 'failed', message: 'No connection.' })
    fireEvent.click(screen.getByRole('button', { name: /Update failed. No connection./ }))
    expect(checkForUpdate).toHaveBeenCalledOnce()
    expect(installUpdate).not.toHaveBeenCalled()
  })
})
