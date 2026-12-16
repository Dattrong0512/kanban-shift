import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { PermissionRules } from '../../lib/permissions'
import { PermissionSettings } from './PermissionSettings'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

describe('PermissionSettings (D15)', () => {
  it('lists built-in tiers and rules, adds a deny rule and removes a rule', async () => {
    const calls: string[] = []
    let data: PermissionRules = {
      builtIn: { alwaysDenied: ['git push, git commit'], alwaysAllowed: ['read-only commands'] },
      rules: [
        { id: 'r1', projectId: 'p1', ticketId: null, kind: 'command', pattern: 'make deploy', decision: 'allow', source: 'approval', createdAt: 1 },
        { id: 'r2', projectId: 'p1', ticketId: 't1', kind: 'tool', pattern: 'webfetch', decision: 'allow', source: 'approval', createdAt: 2 },
      ],
    }
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? 'GET'} ${url} ${init?.body ? String(init.body) : ''}`.trim())

      if (init?.method === 'POST') {
        return Promise.resolve(json({}))
      }

      if (init?.method === 'DELETE') {
        data = { ...data, rules: data.rules.filter((r) => r.id !== 'r1') }
        return Promise.resolve(new Response(null, { status: 204 }))
      }

      return Promise.resolve(json(data))
    }))
    render(<PermissionSettings projectId="p1" />)

    expect(await screen.findByText('git push, git commit')).toBeInTheDocument()
    expect(screen.getByText('make deploy')).toBeInTheDocument()
    expect(screen.getByText('this ticket only')).toBeInTheDocument()

    fireEvent.change(screen.getByLabelText('Decision'), { target: { value: 'deny' } })
    fireEvent.change(screen.getByLabelText('Pattern'), { target: { value: 'npm publish *' } })
    fireEvent.click(screen.getByRole('button', { name: /Add rule/ }))
    await waitFor(() => expect(calls).toContain('POST /api/projects/p1/permission-rules {"kind":"command","pattern":"npm publish *","decision":"deny"}'))

    fireEvent.click(screen.getByRole('button', { name: 'Remove rule make deploy' }))
    await waitFor(() => expect(screen.queryByText('make deploy')).not.toBeInTheDocument())
    expect(calls).toContain('DELETE /api/projects/p1/permission-rules/r1')

    const note = screen.getByText(/A trailing \* matches any command/)
    expect(note).toHaveClass('text-[12px]')
    expect(note).not.toHaveClass('text-[11px]')
  })
})
