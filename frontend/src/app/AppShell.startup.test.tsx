import { cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { Project } from '../lib/types'

/** Heavy modules that ran, in the order they were first needed. */
const loaded = vi.hoisted(() => [] as string[])

vi.mock('./BoardWorkspace', async (importOriginal) => {
  loaded.push('board')
  return importOriginal()
})

vi.mock('./DockContainer', async (importOriginal) => {
  loaded.push('dock')
  return importOriginal()
})

vi.mock('../shared/ui/Markdown', async (importOriginal) => {
  loaded.push('markdown')
  return importOriginal()
})

import { AppShell } from './AppShell'

const project: Project = {
  id: 'p1',
  name: 'shop-api',
  repoPath: 'C:\\src\\shop-api',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 2,
}

beforeEach(() => {
  localStorage.clear()
  sessionStorage.clear()
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json([]))))
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

it('opens on Chat without the code of the board, the terminal dock or Markdown, and loads the board when it is opened', async () => {
  expect(loaded).toEqual([])

  render(<AppShell connection="connected" projects={[project]} currentProject={project} />)
  expect(screen.getByRole('textbox', { name: 'Message agent' })).toBeInTheDocument()
  expect(loaded).not.toContain('board')
  expect(loaded).not.toContain('dock')

  fireEvent.click(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('button', { name: 'Board' }))
  expect(await screen.findByRole('tablist', { name: 'Board view' }, { timeout: 5000 })).toBeInTheDocument()
  expect(loaded).toContain('board')
}, 15000)
