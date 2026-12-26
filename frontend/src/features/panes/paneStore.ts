import { useCallback } from 'react'
import { createStore, useStore } from '../../lib/store'
import { defaultTabFor, type WorkspaceTab } from '../workspace/workspaceLayoutStore'
import { normalizeColumn, type Column } from '../workflow/workflowApi'

export type BuiltinPaneTabKind = 'chat' | 'plan' | 'changes' | 'test' | 'ticket' | 'terminal' | 'pullRequest'

export type PaneTab =
  | { id: string; kind: BuiltinPaneTabKind }
  | { id: string; kind: 'file'; path: string; checkoutId: string }
  | { id: string; kind: 'diff'; path: string; checkoutId: string; against: 'head' | 'base' }

export interface PaneGroup {
  type: 'group'
  id: string
  tabs: PaneTab[]
  active: string | null
}

export interface PaneSplit {
  type: 'split'
  id: string
  direction: 'row' | 'column'
  sizes: number[]
  children: PaneNode[]
}

export type PaneNode = PaneGroup | PaneSplit

export type DropZone = 'center' | 'left' | 'right' | 'top' | 'bottom'

export const WORKSPACE_PANES_STORAGE_KEY = 'kanbanshift.workspacePanes.v1'

const BUILTIN_KINDS = new Set<string>(['chat', 'plan', 'changes', 'test', 'ticket', 'terminal', 'pullRequest'])
const MIN_SPLIT_SIZE = 15

let idCounter = 0

function nextId(prefix: string): string {
  idCounter += 1
  return `${prefix}-${idCounter}`
}

export function paneTabIdForBuiltin(kind: BuiltinPaneTabKind): string {
  return kind
}

export function paneTabIdForFile(checkoutId: string, path: string): string {
  return `file:${checkoutId}:${path}`
}

export function paneTabIdForDiff(checkoutId: string, path: string, against: 'head' | 'base'): string {
  return `diff:${checkoutId}:${against}:${path}`
}

export function workspaceTabToPaneKind(tab: WorkspaceTab): BuiltinPaneTabKind {
  return tab
}

export function paneTabLabel(tab: PaneTab): string {
  switch (tab.kind) {
    case 'chat':
      return 'Chat'
    case 'plan':
      return 'Plan'
    case 'changes':
      return 'Changes'
    case 'test':
      return 'Verification'
    case 'ticket':
      return 'Ticket'
    case 'terminal':
      return 'Terminal'
    case 'pullRequest':
      return 'Pull request'
    case 'file': {
      const name = tab.path.split('/').pop()
      return name && name.length > 0 ? name : tab.path
    }
    case 'diff': {
      const name = tab.path.split('/').pop()
      return `${name && name.length > 0 ? name : tab.path} (${tab.against})`
    }
  }
}

export function defaultPaneLayout(step?: Column | string | null): PaneNode {
  const rightKind = workspaceTabToPaneKind(defaultTabFor(step ?? null))
  return {
    type: 'split',
    id: 'root',
    direction: 'row',
    sizes: [50, 50],
    children: [
      {
        type: 'group',
        id: 'left',
        tabs: [{ id: 'chat', kind: 'chat' }],
        active: 'chat',
      },
      {
        type: 'group',
        id: 'right',
        tabs: [{ id: rightKind, kind: rightKind }],
        active: rightKind,
      },
    ],
  }
}

function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isValidPaneTab(value: unknown): value is PaneTab {
  if (!isPlainObject(value)) {
    return false
  }

  if (typeof value.id !== 'string' || value.id.length === 0 || typeof value.kind !== 'string') {
    return false
  }

  if (BUILTIN_KINDS.has(value.kind)) {
    return true
  }

  if (value.kind === 'file') {
    return (
      typeof value.path === 'string' &&
      value.path.length > 0 &&
      typeof value.checkoutId === 'string' &&
      value.checkoutId.length > 0
    )
  }

  if (value.kind === 'diff') {
    return (
      typeof value.path === 'string' &&
      value.path.length > 0 &&
      typeof value.checkoutId === 'string' &&
      value.checkoutId.length > 0 &&
      (value.against === 'head' || value.against === 'base')
    )
  }

  return false
}

function isValidPaneNode(value: unknown): value is PaneNode {
  if (!isPlainObject(value)) {
    return false
  }

  if (typeof value.id !== 'string' || value.id.length === 0) {
    return false
  }

  if (value.type === 'group') {
    if (!Array.isArray(value.tabs)) {
      return false
    }

    if (!value.tabs.every(isValidPaneTab)) {
      return false
    }

    if (value.active !== null && typeof value.active !== 'string') {
      return false
    }

    return true
  }

  if (value.type === 'split') {
    if (value.direction !== 'row' && value.direction !== 'column') {
      return false
    }

    if (!Array.isArray(value.children) || value.children.length === 0) {
      return false
    }

    if (!Array.isArray(value.sizes) || value.sizes.length !== value.children.length) {
      return false
    }

    if (!value.sizes.every((s) => typeof s === 'number' && Number.isFinite(s) && s > 0)) {
      return false
    }

    return value.children.every(isValidPaneNode)
  }

  return false
}

function normalizeSizes(sizes: readonly number[]): number[] {
  const total = sizes.reduce((sum, s) => sum + (Number.isFinite(s) && s > 0 ? s : 0), 0)

  if (total <= 0) {
    const even = 100 / Math.max(1, sizes.length)
    return sizes.map(() => even)
  }

  return sizes.map((s) => ((Number.isFinite(s) && s > 0 ? s : 0) / total) * 100)
}

export function normalizePaneTree(node: PaneNode): PaneNode {
  if (node.type === 'group') {
    const seen = new Set<string>()
    const tabs: PaneTab[] = []

    for (const tab of node.tabs) {
      if (!seen.has(tab.id)) {
        seen.add(tab.id)
        tabs.push(tab)
      }
    }

    const active =
      node.active && tabs.some((t) => t.id === node.active) ? node.active : (tabs[0]?.id ?? null)

    return { ...node, tabs, active }
  }

  const children: PaneNode[] = []
  const sizes: number[] = []

  for (let i = 0; i < node.children.length; i++) {
    const rawChild = node.children[i]!
    const child = normalizePaneTree(rawChild)
    const size = node.sizes[i] ?? 50

    if (child.type === 'group' && child.tabs.length === 0 && node.children.length > 1) {
      continue
    }

    children.push(child)
    sizes.push(size)
  }

  if (children.length === 0) {
    return { type: 'group', id: node.id, tabs: [], active: null }
  }

  if (children.length === 1) {
    return children[0]!
  }

  return {
    ...node,
    children,
    sizes: normalizeSizes(sizes),
  }
}

export function parsePaneLayout(raw: unknown, step?: Column | string | null): PaneNode {
  if (!isValidPaneNode(raw)) {
    return defaultPaneLayout(step)
  }

  const normalized = normalizePaneTree(raw)

  if (normalized.type === 'group' && normalized.tabs.length === 0) {
    return defaultPaneLayout(step)
  }

  return normalized
}

export function listGroups(root: PaneNode): PaneGroup[] {
  if (root.type === 'group') {
    return [root]
  }

  return root.children.flatMap(listGroups)
}

export function findGroup(root: PaneNode, groupId: string): PaneGroup | null {
  if (root.type === 'group') {
    return root.id === groupId ? root : null
  }

  for (const child of root.children) {
    const found = findGroup(child, groupId)

    if (found) {
      return found
    }
  }

  return null
}

export function findTab(root: PaneNode, tabId: string): { group: PaneGroup; tab: PaneTab } | null {
  if (root.type === 'group') {
    const tab = root.tabs.find((t) => t.id === tabId)
    return tab ? { group: root, tab } : null
  }

  for (const child of root.children) {
    const found = findTab(child, tabId)

    if (found) {
      return found
    }
  }

  return null
}

export function firstGroupId(root: PaneNode): string {
  if (root.type === 'group') {
    return root.id
  }

  return firstGroupId(root.children[0]!)
}

function mapGroups(root: PaneNode, fn: (group: PaneGroup) => PaneGroup): PaneNode {
  if (root.type === 'group') {
    return fn(root)
  }

  return {
    ...root,
    children: root.children.map((child) => mapGroups(child, fn)),
  }
}

function replaceNode(root: PaneNode, targetId: string, replacement: PaneNode): PaneNode {
  if (root.id === targetId) {
    return replacement
  }

  if (root.type === 'group') {
    return root
  }

  return {
    ...root,
    children: root.children.map((child) => replaceNode(child, targetId, replacement)),
  }
}

export function activateTab(root: PaneNode, groupId: string, tabId: string): PaneNode {
  return mapGroups(root, (group) => {
    if (group.id !== groupId) {
      return group
    }

    if (!group.tabs.some((t) => t.id === tabId)) {
      return group
    }

    return group.active === tabId ? group : { ...group, active: tabId }
  })
}

export function openTab(root: PaneNode, tab: PaneTab, targetGroupId?: string): PaneNode {
  const existing = findTab(root, tab.id)

  if (existing) {
    return activateTab(root, existing.group.id, existing.tab.id)
  }

  const desiredGroupId = targetGroupId && findGroup(root, targetGroupId) ? targetGroupId : firstGroupId(root)
  return mapGroups(root, (group) => {
    if (group.id !== desiredGroupId) {
      return group
    }

    return {
      ...group,
      tabs: [...group.tabs, tab],
      active: tab.id,
    }
  })
}

export function closeTab(root: PaneNode, groupId: string, tabId: string): PaneNode {
  const next = mapGroups(root, (group) => {
    if (group.id !== groupId) {
      return group
    }

    const index = group.tabs.findIndex((t) => t.id === tabId)

    if (index < 0) {
      return group
    }

    const tabs = group.tabs.filter((t) => t.id !== tabId)
    let active = group.active

    if (active === tabId) {
      const fallback = tabs[Math.min(index, tabs.length - 1)]
      active = fallback ? fallback.id : null
    }

    return { ...group, tabs, active }
  })

  return normalizePaneTree(next)
}

export function moveTabToGroup(
  root: PaneNode,
  fromGroupId: string,
  tabId: string,
  toGroupId: string,
  insertIndex?: number,
): PaneNode {
  const source = findGroup(root, fromGroupId)
  const target = findGroup(root, toGroupId)

  if (!source || !target) {
    return root
  }

  const tabIndex = source.tabs.findIndex((t) => t.id === tabId)

  if (tabIndex < 0) {
    return root
  }

  const tab = source.tabs[tabIndex]!

  if (fromGroupId === toGroupId) {
    const remaining = source.tabs.filter((t) => t.id !== tabId)
    const bounded =
      insertIndex === undefined
        ? remaining.length
        : Math.max(0, Math.min(remaining.length, insertIndex > tabIndex ? insertIndex - 1 : insertIndex))
    const reordered = [...remaining.slice(0, bounded), tab, ...remaining.slice(bounded)]
    return mapGroups(root, (group) =>
      group.id === fromGroupId ? { ...group, tabs: reordered, active: tab.id } : group,
    )
  }

  const updated = mapGroups(root, (group) => {
    if (group.id === fromGroupId) {
      const tabs = group.tabs.filter((t) => t.id !== tabId)
      const active = group.active === tabId ? (tabs[Math.min(tabIndex, tabs.length - 1)]?.id ?? null) : group.active
      return { ...group, tabs, active }
    }

    if (group.id === toGroupId) {
      const filtered = group.tabs.filter((t) => t.id !== tabId)
      const bounded =
        insertIndex === undefined ? filtered.length : Math.max(0, Math.min(filtered.length, insertIndex))
      const tabs = [...filtered.slice(0, bounded), tab, ...filtered.slice(bounded)]
      return { ...group, tabs, active: tab.id }
    }

    return group
  })

  return normalizePaneTree(updated)
}

export function splitGroupWithTab(
  root: PaneNode,
  fromGroupId: string,
  tabId: string,
  targetGroupId: string,
  zone: Exclude<DropZone, 'center'>,
): PaneNode {
  const source = findGroup(root, fromGroupId)
  const target = findGroup(root, targetGroupId)

  if (!source || !target) {
    return root
  }

  const tab = source.tabs.find((t) => t.id === tabId)

  if (!tab) {
    return root
  }

  if (fromGroupId === targetGroupId && source.tabs.length <= 1) {
    return root
  }

  const withoutSource = mapGroups(root, (group) => {
    if (group.id !== fromGroupId) {
      return group
    }

    const index = group.tabs.findIndex((t) => t.id === tabId)
    const tabs = group.tabs.filter((t) => t.id !== tabId)
    const active =
      group.active === tabId ? (tabs[Math.min(index, tabs.length - 1)]?.id ?? null) : group.active
    return { ...group, tabs, active }
  })

  const currentTarget = findGroup(withoutSource, targetGroupId)

  if (!currentTarget) {
    return normalizePaneTree(withoutSource)
  }

  const newGroup: PaneGroup = {
    type: 'group',
    id: nextId('group'),
    tabs: [tab],
    active: tab.id,
  }

  const direction: 'row' | 'column' = zone === 'left' || zone === 'right' ? 'row' : 'column'
  const before = zone === 'left' || zone === 'top'
  const splitNode: PaneSplit = {
    type: 'split',
    id: nextId('split'),
    direction,
    sizes: [50, 50],
    children: before ? [newGroup, currentTarget] : [currentTarget, newGroup],
  }

  return normalizePaneTree(replaceNode(withoutSource, targetGroupId, splitNode))
}

export function moveTabToOtherPane(root: PaneNode, fromGroupId: string, tabId: string): PaneNode {
  const groups = listGroups(root)
  const other = groups.find((g) => g.id !== fromGroupId)

  if (other) {
    return moveTabToGroup(root, fromGroupId, tabId, other.id)
  }

  return splitGroupWithTab(root, fromGroupId, tabId, fromGroupId, 'right')
}

export function resizeSplit(root: PaneNode, splitId: string, dividerIndex: number, firstSizePercent: number): PaneNode {
  if (root.type === 'group') {
    return root
  }

  if (root.id === splitId) {
    if (dividerIndex < 0 || dividerIndex >= root.children.length - 1) {
      return root
    }

    const sizes = [...root.sizes]
    const a = sizes[dividerIndex] ?? 0
    const b = sizes[dividerIndex + 1] ?? 0
    const combined = a + b

    if (combined <= 0) {
      return root
    }

    const minSize = Math.min(MIN_SPLIT_SIZE, combined / 2)
    const clampedFirst = Math.max(minSize, Math.min(combined - minSize, firstSizePercent))
    sizes[dividerIndex] = clampedFirst
    sizes[dividerIndex + 1] = combined - clampedFirst
    return { ...root, sizes: normalizeSizes(sizes) }
  }

  return {
    ...root,
    children: root.children.map((child) => resizeSplit(child, splitId, dividerIndex, firstSizePercent)),
  }
}

export function closeGroup(root: PaneNode, groupId: string): PaneNode {
  const groups = listGroups(root)

  if (groups.length <= 1) {
    return root
  }

  const emptied = mapGroups(root, (group) =>
    group.id === groupId ? { ...group, tabs: [], active: null } : group,
  )
  return normalizePaneTree(emptied)
}

/**
 * Opens the tab that matches the ticket's new workflow step if that tab is currently closed.
 * Existing tabs and splits are kept.
 */
export function syncTicketStep(root: PaneNode, step: Column | string): PaneNode {
  const normalized = normalizeColumn(step)
  const kind = workspaceTabToPaneKind(defaultTabFor(normalized))
  const existing = findTab(root, kind)

  if (existing) {
    return activateTab(root, existing.group.id, existing.tab.id)
  }

  const groups = listGroups(root)
  const target = groups[groups.length - 1]
  const tab: PaneTab = { id: kind, kind }

  if (!target) {
    return defaultPaneLayout(normalized)
  }

  return openTab(root, tab, target.id)
}

type PersistedPanes = Record<string, PaneNode>

function readAllPersisted(): PersistedPanes {
  try {
    const raw = localStorage.getItem(WORKSPACE_PANES_STORAGE_KEY)

    if (!raw) {
      return {}
    }

    const parsed: unknown = JSON.parse(raw)

    if (!isPlainObject(parsed)) {
      return {}
    }

    return parsed as PersistedPanes
  } catch {
    return {}
  }
}

function writeAllPersisted(map: PersistedPanes): void {
  try {
    localStorage.setItem(WORKSPACE_PANES_STORAGE_KEY, JSON.stringify(map))
  } catch {
    // Storage unavailable.
  }
}

interface PaneStoreState {
  byTicket: Record<string, PaneNode>
}

const paneStore = createStore<PaneStoreState>({ byTicket: readAllPersisted() })

export function loadTicketPanes(ticketId: string, step?: Column | string | null): PaneNode {
  const state = paneStore.getState()
  const raw = state.byTicket[ticketId]
  return parsePaneLayout(raw, step)
}

export function saveTicketPanes(ticketId: string, node: PaneNode): void {
  const normalized = normalizePaneTree(node)
  paneStore.setState((prev) => {
    const nextMap = { ...prev.byTicket, [ticketId]: normalized }
    writeAllPersisted(nextMap)
    return { byTicket: nextMap }
  })
}

export function updateTicketPanes(
  ticketId: string,
  updater: (current: PaneNode) => PaneNode,
  step?: Column | string | null,
): void {
  const current = loadTicketPanes(ticketId, step)
  const next = updater(current)

  if (!Object.is(next, current)) {
    saveTicketPanes(ticketId, next)
  }
}

export function useTicketPanes(ticketId: string, step?: Column | string | null): PaneNode {
  const select = useCallback(
    (state: PaneStoreState) => parsePaneLayout(state.byTicket[ticketId], step),
    [ticketId, step],
  )
  return useStore(paneStore, select)
}

export function resetPaneStoreForTests(): void {
  idCounter = 0

  try {
    localStorage.removeItem(WORKSPACE_PANES_STORAGE_KEY)
  } catch {
    // Ignore storage failures in test teardown.
  }

  paneStore.setState({ byTicket: {} })
}
