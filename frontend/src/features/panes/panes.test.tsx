import { createEvent, fireEvent, render, screen } from '@testing-library/react'
import { useState } from 'react'
import { afterEach, describe, expect, it } from 'vitest'
import { PaneLayout } from './PaneLayout'
import {
  WORKSPACE_PANES_STORAGE_KEY,
  activateTab,
  closeGroup,
  closeTab,
  defaultPaneLayout,
  listGroups,
  loadTicketPanes,
  moveTabToGroup,
  parsePaneLayout,
  resetPaneStoreForTests,
  resizeSplit,
  saveTicketPanes,
  splitGroupWithTab,
  syncTicketStep,
  type PaneNode,
} from './paneStore'

afterEach(() => {
  resetPaneStoreForTests()
})

describe('paneStore', () => {
  it('builds default layout with chat left and step tab right', () => {
    const layout = defaultPaneLayout('plan')
    const groups = listGroups(layout)
    expect(groups).toHaveLength(2)
    expect(groups[0]?.tabs[0]?.kind).toBe('chat')
    expect(groups[1]?.tabs[0]?.kind).toBe('plan')
  })

  it('falls back to default for broken JSON or unknown tab kinds', () => {
    localStorage.setItem(WORKSPACE_PANES_STORAGE_KEY, '{not-json')
    expect(listGroups(loadTicketPanes('t-1', 'testing'))[1]?.tabs[0]?.kind).toBe('test')

    const unknown = parsePaneLayout(
      { type: 'group', id: 'g', tabs: [{ id: 'x', kind: 'unknown' }], active: 'x' },
      'implement',
    )
    expect(listGroups(unknown)[1]?.tabs[0]?.kind).toBe('changes')
  })

  it('supports activate, move, split right/down, resize, close tab, close group, and syncTicketStep', () => {
    let tree: PaneNode = {
      type: 'group',
      id: 'g1',
      tabs: [
        { id: 'chat', kind: 'chat' },
        { id: 'plan', kind: 'plan' },
        { id: 'ticket', kind: 'ticket' },
      ],
      active: 'chat',
    }

    tree = activateTab(tree, 'g1', 'plan')
    expect(listGroups(tree)[0]?.active).toBe('plan')

    tree = splitGroupWithTab(tree, 'g1', 'ticket', 'g1', 'right')
    expect(tree.type).toBe('split')
    expect(listGroups(tree)).toHaveLength(2)
    expect(tree.type === 'split' && tree.direction).toBe('row')

    const [left, right] = listGroups(tree)
    tree = splitGroupWithTab(tree, left!.id, 'plan', right!.id, 'bottom')
    expect(listGroups(tree)).toHaveLength(3)

    if (tree.type === 'split') {
      tree = resizeSplit(tree, tree.id, 0, 70)
      expect(tree.type === 'split' && Math.round(tree.sizes[0]!)).toBe(70)
    }

    const [gA, gB] = listGroups(tree)
    tree = moveTabToGroup(tree, gB!.id, 'ticket', gA!.id)
    expect(listGroups(tree)).toHaveLength(2)

    tree = closeTab(tree, gA!.id, 'ticket')
    expect(listGroups(tree)[0]?.tabs.some((t) => t.id === 'ticket')).toBe(false)

    tree = closeGroup(tree, listGroups(tree)[1]!.id)
    expect(listGroups(tree)).toHaveLength(1)

    tree = syncTicketStep(tree, 'testing')
    expect(listGroups(tree)[0]?.tabs.some((t) => t.kind === 'test')).toBe(true)

    saveTicketPanes('t-2', tree)
    expect(listGroups(loadTicketPanes('t-2'))[0]?.active).toBe('test')
  })
})

function Harness({ initial }: { initial: PaneNode }) {
  const [root, setRoot] = useState(initial)
  return (
    <PaneLayout
      root={root}
      onChange={setRoot}
      keepMounted={(tab) => tab.kind === 'terminal'}
      renderTab={(tab) => <div data-testid={`content-${tab.id}`}>Content {tab.kind}</div>}
    />
  )
}

describe('PaneLayout', () => {
  it('supports arrow keys, Delete, keepMounted, tab menu splits, and drag-drop right edge split', () => {
    render(
      <Harness
        initial={{
          type: 'group',
          id: 'main',
          tabs: [
            { id: 'chat', kind: 'chat' },
            { id: 'terminal', kind: 'terminal' },
            { id: 'plan', kind: 'plan' },
          ],
          active: 'chat',
        }}
      />,
    )

    // Hidden terminal tab stays mounted.
    expect(screen.getByTestId('content-terminal')).toBeInTheDocument()
    expect(screen.getByTestId('content-terminal').parentElement).toHaveAttribute('hidden')

    const chatTab = screen.getByRole('tab', { name: 'Chat' })
    fireEvent.keyDown(chatTab, { key: 'ArrowRight' })
    expect(screen.getByRole('tab', { name: 'Terminal' })).toHaveAttribute('aria-selected', 'true')

    // Menu Split right splits tab into a new group.
    fireEvent.click(screen.getByRole('button', { name: 'Actions for Plan' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Split right' }))
    expect(screen.getAllByRole('region')).toHaveLength(2)

    // Drag Terminal onto the right edge of the second pane body.
    const terminalTabWrap = screen.getByRole('tab', { name: 'Terminal' }).parentElement!
    const secondPane = screen.getAllByRole('region')[1]!
    const body = secondPane.querySelector('[data-pane-body]')!

    Object.defineProperty(body, 'getBoundingClientRect', {
      value: () => ({ left: 0, top: 0, width: 400, height: 300, right: 400, bottom: 300, x: 0, y: 0, toJSON: () => ({}) }),
    })

    fireEvent.dragStart(terminalTabWrap)
    // jsdom has no DragEvent, so its drag events lose the pointer position.
    for (const type of ['dragOver', 'drop'] as const) {
      const event = createEvent[type](body)
      Object.defineProperties(event, { clientX: { value: 380 }, clientY: { value: 150 } })
      fireEvent(body, event)
    }
    expect(screen.getAllByRole('region')).toHaveLength(3)

    // Delete closes the active tab.
    const activePlan = screen.getByRole('tab', { name: 'Plan' })
    fireEvent.keyDown(activePlan, { key: 'Delete' })
    expect(screen.queryByRole('tab', { name: 'Plan' })).toBeNull()
  })
})
