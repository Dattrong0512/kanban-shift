import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { VerificationTab } from './VerificationTab'

const existing = {
  id: 'v1',
  name: 'unit',
  command: 'npm test',
  cwd: '',
  timeoutSeconds: 600,
  required: true,
  reportPath: 'reports/junit.xml',
  source: 'user',
  status: 'approved',
}

function stubApi() {
  const posts: unknown[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === 'POST') {
        posts.push(JSON.parse(String(init.body)))
        return Promise.resolve(Response.json(existing))
      }

      if (init?.method === 'DELETE') {
        return Promise.resolve(new Response(null, { status: 204 }))
      }

      return Promise.resolve(url.endsWith('/verification') ? Response.json({ commands: [existing], configHash: 'h' }) : Response.json([]))
    }),
  )
  return posts
}

afterEach(() => vi.unstubAllGlobals())

it('sends the report file of a new command and shows the one of a stored command', async () => {
  const posts = stubApi()
  render(<VerificationTab projectId="p1" />)
  expect(await screen.findByText('report: reports/junit.xml')).toBeInTheDocument()

  fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'api' } })
  fireEvent.change(screen.getByLabelText('Command'), { target: { value: 'go test' } })
  fireEvent.change(screen.getByLabelText('Report file (optional)'), { target: { value: ' out/*.xml ' } })
  fireEvent.click(screen.getByRole('button', { name: 'Add command' }))

  await waitFor(() => expect(posts).toEqual([{ name: 'api', command: 'go test', timeoutSeconds: 600, required: true, reportPath: 'out/*.xml' }]))
  await waitFor(() => expect(screen.getByLabelText('Report file (optional)')).toHaveValue(''))
})
