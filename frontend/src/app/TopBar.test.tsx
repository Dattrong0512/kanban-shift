import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import viCatalog from '../../locales/vi.json'
import { changeLanguage, resetLanguageForTests } from '../lib/i18n'
import type { Project } from '../lib/types'
import { TopBar } from './TopBar'

const PROJECT: Project = {
  id: 'p1',
  name: 'shop-api',
  repoPath: 'C:\\src\\shop-api',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 2,
}

describe('TopBar', () => {
  beforeEach(() => {
    localStorage.clear()
    resetLanguageForTests()
  })

  afterEach(() => {
    resetLanguageForTests()
  })
  it('renders current view title, workspace name, command palette trigger, and contextual Memory link on Chat', () => {
    const onOpenSidebar = vi.fn()
    const onOpenPalette = vi.fn()
    const onSelectView = vi.fn()

    render(
      <TopBar
        view="chat"
        project={PROJECT}
        sidebarOpen
        onOpenSidebar={onOpenSidebar}
        onOpenPalette={onOpenPalette}
        onSelectView={onSelectView}
      />,
    )

    const bar = screen.getByRole('banner', { name: 'Workspace top bar' })
    expect(within(bar).getByText('Chat')).toBeInTheDocument()
    expect(within(bar).getByText('shop-api')).toBeInTheDocument()
    expect(within(bar).queryByRole('button', { name: 'Open sidebar' })).not.toBeInTheDocument()
    expect(within(bar).queryByRole('button', { name: /^Find/i })).not.toBeInTheDocument()
    expect(within(bar).queryByRole('button', { name: /New session/i })).not.toBeInTheDocument()

    fireEvent.click(within(bar).getByRole('button', { name: 'Memory' }))
    expect(onSelectView).toHaveBeenCalledWith('memory')

    fireEvent.click(within(bar).getByRole('button', { name: /Open command palette/ }))
    expect(onOpenPalette).toHaveBeenCalledOnce()
  })

  it('shows Open sidebar button only when collapsed and hides Memory button off Chat', () => {
    const onOpenSidebar = vi.fn()
    const onOpenPalette = vi.fn()
    const onSelectView = vi.fn()

    render(
      <TopBar
        view="board"
        project={PROJECT}
        sidebarOpen={false}
        onOpenSidebar={onOpenSidebar}
        onOpenPalette={onOpenPalette}
        onSelectView={onSelectView}
      />,
    )

    const bar = screen.getByRole('banner', { name: 'Workspace top bar' })
    expect(within(bar).getByText('Board')).toBeInTheDocument()
    expect(within(bar).queryByRole('button', { name: 'Memory' })).not.toBeInTheDocument()

    fireEvent.click(within(bar).getByRole('button', { name: 'Open sidebar' }))
    expect(onOpenSidebar).toHaveBeenCalledOnce()
  })

  it('shows Memory label when viewing Memory via deep link or context', () => {
    render(
      <TopBar
        view="memory"
        project={PROJECT}
        sidebarOpen
        onOpenSidebar={vi.fn()}
        onOpenPalette={vi.fn()}
        onSelectView={vi.fn()}
      />,
    )

    const bar = screen.getByRole('banner', { name: 'Workspace top bar' })
    expect(within(bar).getByText('Memory')).toBeInTheDocument()
    expect(within(bar).queryByRole('button', { name: 'Memory' })).not.toBeInTheDocument()
  })

  it('updates titles and aria-labels to Vietnamese live', async () => {
    render(
      <TopBar
        view="chat"
        project={PROJECT}
        sidebarOpen={false}
        onOpenSidebar={vi.fn()}
        onOpenPalette={vi.fn()}
        onSelectView={vi.fn()}
      />,
    )

    await act(async () => {
      await changeLanguage('vi')
    })

    const bar = screen.getByRole('banner', { name: viCatalog['nav.topBarAria'] })
    expect(within(bar).getByText(viCatalog['nav.chat'])).toBeInTheDocument()
    expect(within(bar).getByRole('button', { name: viCatalog['nav.memory'] })).toBeInTheDocument()
    expect(within(bar).getByRole('button', { name: viCatalog['nav.openSidebar'] })).toBeInTheDocument()
    expect(within(bar).getByText('shop-api')).toBeInTheDocument()
  })
})
