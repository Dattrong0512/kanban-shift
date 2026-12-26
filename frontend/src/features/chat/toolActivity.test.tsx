import { fireEvent, render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import type { SessionEvent } from '../agents/sessionApi'
import { ChangedFilesCard, type ChangedFile } from './ChangedFilesCard'
import { buildChatTimeline, buildDisplayTimeline, type ChatToolGroupEntry } from './chatStreamModel'
import { compareLines } from './toolActivity'

type Call = [name: string, input: Record<string, unknown>, state?: 'running' | 'failed']

function events(...calls: Array<Call | string>): SessionEvent[] {
  let seq = 0
  return calls.flatMap<object>((call) => {
    if (typeof call === 'string') {
      return [{ seq: ++seq, type: 'reasoningDelta', at: seq, data: { text: call } }]
    }

    const [name, input, state] = call
    const callId = `c${seq}`
    const started = { seq: ++seq, type: 'toolStarted', at: seq, data: { callId, name, input } }
    return state === 'running' ? [started] : [started, { seq: ++seq, type: 'toolCompleted', at: seq, data: { callId, name, isError: state === 'failed' } }]
  }) as SessionEvent[]
}

const display = (...calls: Array<Call | string>) => buildDisplayTimeline(buildChatTimeline([], events(...calls), true))

describe('one line for what the agent did', () => {
  it('names the file, counts the commands and adds up the changed lines', () => {
    const [group, ...rest] = display(
      ['Read', { file_path: 'src/readme.mjs' }],
      'Now the edit.',
      ['Edit', { file_path: 'src/readme.mjs', old_string: 'a\nb\nc', new_string: 'a\nB\nc\nd' }],
      ['Bash', { command: 'npm test' }, 'failed'],
      ['Bash', { command: 'npm test' }],
    ) as [ChatToolGroupEntry]

    expect(rest).toEqual([])
    expect(group.label).toBe('Edited readme.mjs, read readme.mjs, ran 2 commands')
    expect(group.lines).toEqual({ added: 2, removed: 1 })
    expect(group.status).toBe('completed')
    expect(group.items.map((item) => item.kind)).toEqual(['tool', 'reasoning', 'tool', 'tool', 'tool'])
  })

  it('says what runs right now', () => {
    const [group] = display(['Read', { file_path: 'a.ts' }], ['Bash', { command: 'npm run build' }, 'running']) as [ChatToolGroupEntry]
    expect(group.label).toBe('Running npm run build')
    expect(group.status).toBe('running')
  })

  it('reads the patches of Codex', () => {
    const [group] = display(
      ['commandExecution', { command: 'ls' }],
      ['fileChange', {
        changes: [
          { path: 'new.ts', kind: { type: 'add' }, diff: 'one\ntwo\n' },
          { path: 'old.ts', kind: { type: 'update' }, diff: '@@ -1,2 +1,2 @@\n same\n-old\n+new\n' },
        ],
      }],
    ) as [ChatToolGroupEntry]
    expect(group.lines).toEqual({ added: 3, removed: 1 })
  })

  it('keeps a single call and a thought before the first call apart', () => {
    expect(display('Hm.', ['Bash', { command: 'ls' }]).map((entry) => entry.kind)).toEqual(['reasoning', 'tool'])
  })

  it('compares only what differs', () => {
    expect(compareLines('', 'a\nb\n')).toEqual({ added: 2, removed: 0 })
    expect(compareLines('a\nb\nc\nd', 'a\nx\nc\ny\nd')).toEqual({ added: 2, removed: 1 })
    expect(compareLines('same', 'same')).toEqual({ added: 0, removed: 0 })
  })
})

describe('ChangedFilesCard', () => {
  const file = (path: string, additions: number, deletions: number): ChangedFile => ({ path, status: 'modified', additions, deletions })

  it('lists the files with their lines and opens one', () => {
    const onOpenFile = vi.fn()
    const files = Array.from({ length: 7 }, (_, i) => file(`src/checkout/file${i}.ts`, i, 1))
    render(<ChangedFilesCard files={files} live onOpenFile={onOpenFile} />)

    const card = screen.getByRole('region', { name: 'Changed files' })
    expect(within(card).getByRole('heading')).toHaveTextContent('7 files changed')
    expect(within(card).getByText('+21')).toBeInTheDocument()
    expect(within(card).getByText('Live')).toBeInTheDocument()
    expect(within(card).getAllByRole('listitem')).toHaveLength(5)
    fireEvent.click(within(card).getByRole('button', { name: 'Show 2 more' }))
    fireEvent.click(within(card).getByRole('button', { name: /file6\.ts/ }))
    expect(onOpenFile).toHaveBeenCalledWith('src/checkout/file6.ts')
  })
})
