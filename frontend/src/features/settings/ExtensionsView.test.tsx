import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { ExtensionsView } from './ExtensionsView'

afterEach(() => {
  vi.unstubAllGlobals()
})

it('filters metadata without enabling tools and drops stale results when changing scope', async () => {
  const request = vi.fn(async (url: string) => Response.json([{
    provider: 'Claude', kind: 'MCP', name: url.includes('?') ? 'team-server' : 'personal-server', source: '.mcp.json',
  }]))
  vi.stubGlobal('fetch', request)
  render(<ExtensionsView projectId="p1" open={() => {}} />)
  expect(await screen.findByText('personal-server')).toBeVisible()
  fireEvent.change(screen.getByLabelText('Extension scope'), { target: { value: 'Project' } })
  expect(await screen.findByText('team-server')).toBeVisible()
  expect(screen.queryByText('personal-server')).toBeNull()
  fireEvent.change(screen.getByLabelText('Filter provider'), { target: { value: 'Codex' } })
  expect(screen.queryByText('team-server')).toBeNull()
  expect(request).toHaveBeenCalledTimes(2)
})
