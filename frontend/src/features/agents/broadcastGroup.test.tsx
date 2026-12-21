import { useState } from 'react'
import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import {
  ACTIVITY_TAB_ID,
  INITIAL_BROADCAST_STATE,
  dispatchBroadcastInput,
  pruneBroadcastGroup,
  resolveBroadcastTargets,
  toggleBroadcastEnabled,
  toggleBroadcastTab,
  useBroadcastGroup,
} from './broadcastGroup'

function DockBroadcastHarness({
  terminals,
  onSendInput,
}: {
  terminals: { id: string; key: string; label: string }[]
  onSendInput: (terminalId: string, data: string) => void
}) {
  const [activeTab, setActiveTab] = useState<string>(terminals[0]?.id ?? ACTIVITY_TAB_ID)
  const broadcast = useBroadcastGroup(terminals.map((t) => t.id))

  return (
    <div>
      <div role="tablist" aria-label="Agents">
        <button
          type="button"
          role="tab"
          aria-selected={activeTab === ACTIVITY_TAB_ID}
          onClick={(e) => broadcast.handleTabClick(ACTIVITY_TAB_ID, e, setActiveTab)}
        >
          Activity
        </button>
        {terminals.map((t) => {
          const grouped = broadcast.isGrouped(t.id)
          return (
            <button
              key={t.id}
              type="button"
              role="tab"
              aria-selected={activeTab === t.id}
              data-grouped={grouped ? 'true' : 'false'}
              onClick={(e) => broadcast.handleTabClick(t.id, e, setActiveTab)}
            >
              <span className={grouped ? 'underline decoration-primary decoration-2 underline-offset-[3px]' : ''}>{t.key}</span>
              <span>{t.label}</span>
            </button>
          )
        })}
        <button
          type="button"
          aria-pressed={broadcast.broadcastEnabled}
          aria-label={broadcast.groupedIds.size > 0 ? `Broadcast input (${broadcast.groupedIds.size} tabs grouped)` : 'Broadcast input'}
          onClick={broadcast.toggleBroadcast}
        >
          Broadcast
        </button>
      </div>

      {activeTab !== ACTIVITY_TAB_ID && (
        <button
          type="button"
          onClick={() => {
            void broadcast.dispatchInput(activeTab, 'git status\r', onSendInput)
          }}
        >
          Type command
        </button>
      )}
    </div>
  )
}

describe('broadcastGroup', () => {
  it('toggles tabs with Ctrl+click, ignores Activity, auto-enables on 2+ tabs, and dispatches only to grouped tabs', async () => {
    let state = INITIAL_BROADCAST_STATE

    // Activity tab can never be added to the broadcast group.
    state = toggleBroadcastTab(state, ACTIVITY_TAB_ID)
    expect(state.groupIds.size).toBe(0)
    expect(state.enabled).toBe(false)

    // Grouping 1 tab keeps broadcast off until a 2nd tab joins or user toggles manually.
    state = toggleBroadcastTab(state, 'term-1')
    expect([...state.groupIds]).toEqual(['term-1'])
    expect(state.enabled).toBe(false)

    // Grouping a 2nd tab automatically enables broadcast.
    state = toggleBroadcastTab(state, 'term-2')
    expect([...state.groupIds]).toEqual(['term-1', 'term-2'])
    expect(state.enabled).toBe(true)

    // Active tab inside group fans out to every grouped tab, not ungrouped term-3.
    const open = new Set(['term-1', 'term-2', 'term-3'])
    const sent: Array<[string, string]> = []
    const targets = await dispatchBroadcastInput(
      state,
      'term-1',
      'hello\r',
      (id, data) => {
        sent.push([id, data])
      },
      open,
    )
    expect(targets).toEqual(['term-1', 'term-2'])
    expect(sent).toEqual([
      ['term-1', 'hello\r'],
      ['term-2', 'hello\r'],
    ])

    // Typing in an ungrouped tab (term-3) dispatches only to term-3.
    expect(resolveBroadcastTargets(state, 'term-3', open)).toEqual(['term-3'])

    // Turning broadcast off keeps the group intact but sends only to the active tab.
    state = toggleBroadcastEnabled(state)
    expect(state.enabled).toBe(false)
    expect([...state.groupIds]).toEqual(['term-1', 'term-2'])
    expect(resolveBroadcastTargets(state, 'term-1', open)).toEqual(['term-1'])

    // Pruning when a grouped tab closes removes it and disables broadcast when < 2 remain.
    const enabledAgain = toggleBroadcastEnabled(state)
    const pruned = pruneBroadcastGroup(enabledAgain, new Set(['term-1', 'term-3']))
    expect([...pruned.groupIds]).toEqual(['term-1'])
    expect(pruned.enabled).toBe(false)
  })

  it('supports Ctrl+click / Meta+click dock tab grouping, preserves group on normal switch, and toggles Broadcast button', async () => {
    const sendInput = vi.fn()
    render(
      <DockBroadcastHarness
        terminals={[
          { id: 't1', key: 'DSDR-1', label: 'Claude Code' },
          { id: 't2', key: 'DSDR-2', label: 'Codex' },
          { id: 't3', key: 'DSDR-3', label: 'Claude Code' },
        ]}
        onSendInput={sendInput}
      />,
    )

    const activityTab = screen.getByRole('tab', { name: 'Activity' })
    const tab1 = screen.getByRole('tab', { name: /DSDR-1/ })
    const tab2 = screen.getByRole('tab', { name: /DSDR-2/ })
    const tab3 = screen.getByRole('tab', { name: /DSDR-3/ })
    const toggleBtn = screen.getByRole('button', { name: /Broadcast input/ })

    expect(toggleBtn).toHaveAttribute('aria-pressed', 'false')

    // Ctrl+clicking Activity does not group it.
    fireEvent.click(activityTab, { ctrlKey: true })
    expect(toggleBtn).toHaveAttribute('aria-pressed', 'false')
    expect(activityTab).toHaveAttribute('aria-selected', 'true')

    // Switch back to tab 1, then Ctrl+click tab 1 and Meta+click tab 2 to form a 2-tab group.
    fireEvent.click(tab1)
    fireEvent.click(tab1, { ctrlKey: true })
    fireEvent.click(tab2, { metaKey: true })

    expect(tab1).toHaveAttribute('data-grouped', 'true')
    expect(tab2).toHaveAttribute('data-grouped', 'true')
    expect(tab3).toHaveAttribute('data-grouped', 'false')
    expect(toggleBtn).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByText('DSDR-1')).toHaveClass('underline')
    expect(screen.getByText('DSDR-2')).toHaveClass('underline')
    expect(screen.getByText('DSDR-3')).not.toHaveClass('underline')

    // Typing dispatches to t1 and t2, NOT t3.
    fireEvent.click(screen.getByRole('button', { name: 'Type command' }))
    expect(sendInput).toHaveBeenCalledTimes(2)
    expect(sendInput).toHaveBeenCalledWith('t1', 'git status\r')
    expect(sendInput).toHaveBeenCalledWith('t2', 'git status\r')
    expect(sendInput).not.toHaveBeenCalledWith('t3', expect.anything())

    // Normal click on tab 3 switches focus WITHOUT clearing the broadcast group, and typing goes only to t3.
    sendInput.mockClear()
    fireEvent.click(tab3)
    expect(tab3).toHaveAttribute('aria-selected', 'true')
    expect(tab1).toHaveAttribute('data-grouped', 'true')
    expect(tab2).toHaveAttribute('data-grouped', 'true')
    fireEvent.click(screen.getByRole('button', { name: 'Type command' }))
    expect(sendInput).toHaveBeenCalledTimes(1)
    expect(sendInput).toHaveBeenCalledWith('t3', 'git status\r')

    // Normal click back to tab 2, toggle Broadcast OFF -> input goes only to t2.
    sendInput.mockClear()
    fireEvent.click(tab2)
    fireEvent.click(toggleBtn)
    expect(toggleBtn).toHaveAttribute('aria-pressed', 'false')
    fireEvent.click(screen.getByRole('button', { name: 'Type command' }))
    expect(sendInput).toHaveBeenCalledTimes(1)
    expect(sendInput).toHaveBeenCalledWith('t2', 'git status\r')
  })
})
