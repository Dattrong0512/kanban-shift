import { act, render, waitFor } from '@testing-library/react'
import { HubConnectionState } from '@microsoft/signalr'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { KanbanShiftDesktop } from '../../lib/desktop'
import { Realtime, type EventEnvelope } from '../../lib/realtime'
import { NeedsYouNotifier, useOpenFromNote, type TicketPlace } from './notifications'

const item = (id: string) => ({ id, since: 1, ticketId: `t-${id}`, ticketKey: `KS-${id}`, kind: 'question', text: 'Which database?' })

let items: ReturnType<typeof item>[]
let emit: (batch: EventEnvelope[]) => void

function realtime(): Realtime {
  const connection = {
    state: HubConnectionState.Connected,
    on: (event: string, listener: (batch: EventEnvelope[]) => void) => {
      if (event === 'events') {
        emit = listener
      }
    },
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    start: vi.fn(async () => undefined),
    stop: vi.fn(async () => undefined),
    invoke: vi.fn(async () => undefined),
  }
  return new Realtime('http://127.0.0.1/hubs/app', connection as never)
}

const changed = () => act(async () => emit([{ id: 'e', type: 'needsYouChanged', at: 1, projectId: 'p1', payload: {} }]))

function Host({ rt, onOpen }: { rt: Realtime; onOpen: (place: TicketPlace) => void }) {
  useOpenFromNote(onOpen)
  return <NeedsYouNotifier projectId="p1" realtime={rt} onOpen={onOpen} />
}

beforeEach(() => {
  items = [item('1')]
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json({ items }))))
})

afterEach(() => {
  delete window.kanbanshiftDesktop
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('NeedsYouNotifier', () => {
  it('tells Desktop only about new items while another window is in front, and opens the ticket of a clicked note', async () => {
    const focus = vi.spyOn(document, 'hasFocus').mockReturnValue(false)
    const notify = vi.fn()
    let click: (ticketId: string) => void = () => undefined
    window.kanbanshiftDesktop = { notify, onOpenTicket: (listener: typeof click) => ((click = listener), () => undefined) } as unknown as KanbanShiftDesktop
    const onOpen = vi.fn()
    render(<Host rt={realtime()} onOpen={onOpen} />)
    await waitFor(() => expect(fetch).toHaveBeenCalledOnce())

    items = [item('1'), item('2')]
    await changed()
    await waitFor(() => expect(notify).toHaveBeenCalledOnce())
    expect(notify).toHaveBeenCalledWith({ title: 'KS-2 needs you', body: 'Which database?', ticketId: 't-2' })

    act(() => click('t-2'))
    expect(onOpen).toHaveBeenCalledWith({ projectId: 'p1', ticketId: 't-2' })

    // The user looks at the app, so the badge is enough.
    focus.mockReturnValue(true)
    items = [...items, item('3')]
    await changed()
    await waitFor(() => expect(fetch).toHaveBeenCalledTimes(3))
    expect(notify).toHaveBeenCalledOnce()
  })

  it('stays quiet in a browser that was not allowed to notify', async () => {
    vi.spyOn(document, 'hasFocus').mockReturnValue(false)
    const show = vi.fn()
    vi.stubGlobal('Notification', Object.assign(show, { permission: 'default' }))
    render(<Host rt={realtime()} onOpen={vi.fn()} />)
    await waitFor(() => expect(fetch).toHaveBeenCalledOnce())

    items = [item('1'), item('2')]
    await changed()
    await waitFor(() => expect(fetch).toHaveBeenCalledTimes(2))
    expect(show).not.toHaveBeenCalled()
  })
})
