import { createEvent, fireEvent, render, screen, within } from '@testing-library/react'
import { useState } from 'react'
import { describe, expect, it } from 'vitest'
import { PaneLayout } from './PaneLayout'
import {
  activateTab,
  builtinTab,
  closeGroup,
  closeTab,
  defaultPanes,
  diffTab,
  fileTab,
  findTab,
  listGroups,
  moveTabToGroup,
  moveTabToOtherPane,
  openTab,
  parsePanes,
  resizeSplit,
  splitGroupWithTab,
  withoutTabs,
  WORKSPACE_TABS,
  type PaneNode,
  type PaneTab,
} from './paneTree'

const kinds = (panes: PaneNode) => listGroups(panes).map((group) => group.tabs.map((tab) => tab.kind))
const actives = (panes: PaneNode) => listGroups(panes).map((group) => group.active)

describe('paneTree', () => {
  it('starts with the chat on the left and the tab of the step on the right', () => {
    expect(kinds(defaultPanes('implement'))).toEqual([['chat'], [...WORKSPACE_TABS]])
    expect(actives(defaultPanes('implement'))).toEqual(['chat', 'changes'])
  })

  it('reads a saved layout, and nothing that is broken or has no chat', () => {
    const panes = openTab(defaultPanes('plan'), fileTab('c1', 'src/a.ts'))
    expect(parsePanes(JSON.parse(JSON.stringify(panes)))).toEqual(panes)
    expect(parsePanes({ type: 'group', id: 'g', tabs: [{ id: 'x', kind: 'unknown' }], active: 'x' })).toBeNull()
    expect(parsePanes({ type: 'group', id: 'g', tabs: [builtinTab('plan')], active: 'plan' })).toBeNull()
    expect(parsePanes('{')).toBeNull()
  })

  it('opens a file beside the work, once, and gives it its own tab per version', () => {
    let panes = openTab(defaultPanes('plan'), fileTab('c1', 'src/a.ts'))
    panes = openTab(panes, diffTab('c1', 'src/a.ts', 'head'))
    panes = openTab(panes, fileTab('c1', 'src/a.ts'))
    expect(kinds(panes)).toEqual([['chat'], [...WORKSPACE_TABS, 'file', 'diff']])
    expect(findTab(panes, 'file:c1:src/a.ts')?.group.active).toBe('file:c1:src/a.ts')
  })

  it('splits, resizes, moves and closes without losing a tab', () => {
    let panes = activateTab(defaultPanes('plan'), 'right', 'terminal')
    panes = splitGroupWithTab(panes, 'right', 'terminal', 'right', 'bottom')
    expect(kinds(panes)).toEqual([['chat'], ['plan', 'changes', 'test', 'ticket', 'logs'], ['terminal']])

    const [chat, work, terminal] = listGroups(panes)
    const split = panes.type === 'split' ? panes.children[1]! : panes
    panes = resizeSplit(panes, work!.id, terminal!.id, 0.7)
    const resized = panes.type === 'split' ? panes.children[1]! : panes
    expect(resized.id).toBe(split.id)
    expect(resized.type === 'split' && resized.sizes.map(Math.round)).toEqual([70, 30])

    panes = moveTabToGroup(panes, work!.id, 'plan', chat!.id)
    expect(kinds(panes)).toEqual([['chat', 'plan'], ['changes', 'test', 'ticket', 'logs'], ['terminal']])
    panes = moveTabToOtherPane(panes, chat!.id, 'plan')
    expect(findTab(panes, 'plan')?.group.id).not.toBe(chat!.id)

    panes = closeTab(panes, terminal!.id, 'terminal')
    expect(findTab(panes, 'terminal')).toBeNull()
    expect(listGroups(panes)).toHaveLength(2)
  })

  it('opens a closed work tab next to the chat when no other pane is left', () => {
    const chatOnly = closeGroup(defaultPanes('plan'), 'right')
    const panes = openTab(withoutTabs(chatOnly, (tab) => tab.kind !== 'chat')!, builtinTab('test'))
    expect(findTab(panes, 'chat')?.group.active).toBe('chat')
    expect(findTab(panes, 'test')?.group.active).toBe('test')
  })
})

const tabs = (...kindsOf: ('chat' | 'plan' | 'terminal')[]): PaneNode => ({ type: 'group', id: 'main', tabs: kindsOf.map(builtinTab), active: kindsOf[0]! })
const panes = () => [...document.querySelectorAll<HTMLElement>('[data-pane-group]')]

function Harness({ initial, closedTabs }: { initial: PaneNode; closedTabs?: PaneTab[] }) {
  const [root, setRoot] = useState(initial)
  return (
    <PaneLayout
      root={root}
      onChange={(change) => setRoot(change)}
      keepMounted={(tab) => tab.kind === 'terminal'}
      closedTabs={closedTabs}
      renderTab={(tab) => <div data-testid={`content-${tab.id}`}>Content {tab.kind}</div>}
    />
  )
}

const menu = (pane: HTMLElement, item: string, button = 'Pane actions') => {
  fireEvent.click(within(pane).getByRole('button', { name: button }))
  fireEvent.click(within(pane).getByRole('menuitem', { name: item }))
}

describe('PaneLayout', () => {
  it('moves between tabs with the arrow keys and keeps a hidden terminal mounted', () => {
    render(<Harness initial={tabs('chat', 'terminal', 'plan')} />)
    expect(screen.getByTestId('content-terminal').parentElement).toHaveAttribute('hidden')
    expect(screen.queryByTestId('content-plan')).toBeNull()

    fireEvent.keyDown(screen.getByRole('tab', { name: 'Chat' }), { key: 'ArrowRight' })
    expect(screen.getByRole('tab', { name: 'Terminal' })).toHaveAttribute('aria-selected', 'true')
    expect(screen.getByRole('tab', { name: 'Terminal' })).toHaveFocus()
    fireEvent.keyDown(screen.getByRole('tab', { name: 'Terminal' }), { key: 'End' })
    expect(screen.getByTestId('content-plan')).toBeVisible()
  })

  it('splits a pane from its menu and keeps the tab of a chat that is alone', () => {
    render(<Harness initial={tabs('plan', 'chat')} />)
    menu(panes()[0]!, 'Split Plan right')
    expect(panes()).toHaveLength(2)
    expect(within(screen.getByRole('tablist', { name: 'Chat pane' })).getAllByRole('tab')).toHaveLength(1)
    expect(within(screen.getByRole('tablist', { name: 'Ticket workspace' })).getByRole('tab', { name: 'Plan' })).toBeInTheDocument()
  })

  it('opens a closed tab again in the pane whose add button was used', () => {
    render(<Harness initial={tabs('plan', 'chat')} closedTabs={[builtinTab('ticket')]} />)
    menu(panes()[0]!, 'Open Ticket', 'Open a tab')
    expect(screen.getByRole('tab', { name: 'Ticket' })).toHaveAttribute('aria-selected', 'true')
  })

  it('closes a file with Delete, but never a tab of the ticket', () => {
    render(<Harness initial={openTab(defaultPanes('plan'), fileTab('c1', 'src/a.ts'))} />)
    fireEvent.keyDown(screen.getByRole('tab', { name: 'a.ts' }), { key: 'Delete' })
    expect(screen.queryByRole('tab', { name: 'a.ts' })).toBeNull()
    fireEvent.keyDown(screen.getByRole('tab', { name: 'Plan' }), { key: 'Delete' })
    expect(screen.getByRole('tab', { name: 'Plan' })).toBeInTheDocument()
  })

  it('closes the active workspace tab with its close button and focuses its neighbor', () => {
    render(<Harness initial={tabs('plan', 'terminal')} />)

    fireEvent.click(screen.getByRole('button', { name: 'Close Plan' }))

    expect(screen.queryByRole('tab', { name: 'Plan' })).not.toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Terminal' })).toHaveFocus()
    expect(screen.queryByRole('button', { name: 'Close Terminal' })).not.toBeInTheDocument()
  })

  it('drops a tab on the edge of a pane as a new pane', () => {
    render(<Harness initial={defaultPanes('plan')} />)
    const body = panes()[0]!.querySelector<HTMLElement>('[data-pane-body]')!
    body.getBoundingClientRect = () => ({ left: 0, top: 0, width: 400, height: 300, right: 400, bottom: 300, x: 0, y: 0, toJSON: () => ({}) })

    fireEvent.dragStart(screen.getByRole('tab', { name: 'Terminal' }).parentElement!)

    // jsdom has no DragEvent, so its drag events lose the pointer position.
    for (const type of ['dragOver', 'drop'] as const) {
      const event = createEvent[type](body)
      Object.defineProperties(event, { clientX: { value: 200 }, clientY: { value: 280 } })
      fireEvent(body, event)
    }

    expect(panes()).toHaveLength(3)
    expect(within(panes()[1]!).getByTestId('content-terminal')).toBeInTheDocument()
  })
})
