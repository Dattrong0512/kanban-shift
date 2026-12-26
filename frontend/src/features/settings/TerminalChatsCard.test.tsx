import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { TerminalChatsCard } from './TerminalChatsCard'

afterEach(() => {
  vi.unstubAllGlobals()
})

it('saves the switch, and keeps the old value when saving fails', async () => {
  let failing = false
  const bodies: unknown[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((_: string, init?: RequestInit) => {
      if (init?.method !== 'PUT') {
        return Promise.resolve(Response.json({ enabled: true }))
      }

      bodies.push(JSON.parse(String(init.body)))
      return Promise.resolve(failing ? Response.json({ error: 'The database is busy.' }, { status: 500 }) : Response.json({ enabled: false }))
    }),
  )

  render(<TerminalChatsCard />)
  const toggle = screen.getByRole('switch', { name: 'Run chats in a terminal' })
  await waitFor(() => expect(toggle).toBeChecked())

  fireEvent.click(toggle)
  await waitFor(() => expect(toggle).not.toBeChecked())
  await waitFor(() => expect(toggle).toBeEnabled())

  failing = true
  fireEvent.click(toggle)
  expect(await screen.findByRole('alert')).toHaveTextContent('The database is busy.')
  expect(toggle).not.toBeChecked()
  expect(bodies).toEqual([{ enabled: false }, { enabled: true }])
})
