import { defaultTabFor, type WorkspaceTab } from '../workspace/workspaceTabs'

/** The panes of a ticket workspace as a tree: groups of tabs, side by side or below each other. Every function returns a new tree. */
export type BuiltinPaneTabKind = 'chat' | WorkspaceTab | 'pullRequest'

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

export const WORKSPACE_TABS: readonly WorkspaceTab[] = ['plan', 'changes', 'test', 'ticket', 'terminal', 'logs']
const BUILTIN_KINDS = new Set<string>(['chat', ...WORKSPACE_TABS, 'pullRequest'])
const MIN_SPLIT_SIZE = 15

/** A saved layout keeps its ids, so a counter alone could give one twice. */
function newId(root: PaneNode, prefix: string): string {
  const used = new Set<string>()
  const collect = (node: PaneNode) => {
    used.add(node.id)

    if (node.type === 'split') {
      node.children.forEach(collect)
    }
  }
  collect(root)
  let number = 1

  while (used.has(`${prefix}-${number}`)) {
    number += 1
  }

  return `${prefix}-${number}`
}

export const builtinTab = (kind: BuiltinPaneTabKind): PaneTab => ({ id: kind, kind })

export const fileTab = (checkoutId: string, path: string): PaneTab => ({ id: `file:${checkoutId}:${path}`, kind: 'file', path, checkoutId })

export const diffTab = (checkoutId: string, path: string, against: 'head' | 'base'): PaneTab => ({
  id: `diff:${checkoutId}:${against}:${path}`,
  kind: 'diff',
  path,
  checkoutId,
  against,
})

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
    case 'logs':
      return 'Logs'
    case 'pullRequest':
      return 'Pull request'
    case 'file': {
      const name = tab.path.split('/').pop()
      return name && name.length > 0 ? name : tab.path
    }
    case 'diff': {
      const name = tab.path.split('/').pop()
      return `${name && name.length > 0 ? name : tab.path} (diff)`
    }
  }
}

/** Chat on the left, everything about the work on the right. */
export function defaultPanes(step: string | null = null): PaneNode {
  return {
    type: 'split',
    id: 'root',
    direction: 'row',
    sizes: [50, 50],
    children: [
      { type: 'group', id: 'left', tabs: [builtinTab('chat')], active: 'chat' },
      { type: 'group', id: 'right', tabs: WORKSPACE_TABS.map(builtinTab), active: defaultTabFor(step) },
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

/** Null for anything that is not a complete layout with a chat. */
export function parsePanes(raw: unknown): PaneNode | null {
  if (!isValidPaneNode(raw)) {
    return null
  }

  const root = normalizePaneTree(raw)
  return findTab(root, 'chat') ? root : null
}

/** The same tree without some tabs, for what is hidden now. Null when nothing is left. */
export function withoutTabs(root: PaneNode, hidden: (tab: PaneTab) => boolean): PaneNode | null {
  const next = normalizePaneTree(
    mapGroups(root, (group) => {
      const tabs = group.tabs.filter((tab) => !hidden(tab))
      return tabs.length === group.tabs.length ? group : { ...group, tabs }
    }),
  )
  return next.type === 'group' && next.tabs.length === 0 ? null : next
}

/** Where a tab about the work opens: the pane that has the most of them, never the pane of the chat alone. */
export function mainGroup(root: PaneNode): PaneGroup | null {
  const count = (group: PaneGroup) => group.tabs.filter((tab) => tab.kind !== 'chat').length
  return listGroups(root).reduce<PaneGroup | null>((best, group) => (count(group) > (best ? count(best) : 0) ? group : best), null)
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

/** Shows a tab. A closed one opens in the main pane, or beside the chat when there is none. */
export function openTab(root: PaneNode, tab: PaneTab): PaneNode {
  const existing = findTab(root, tab.id)

  if (existing) {
    return activateTab(root, existing.group.id, existing.tab.id)
  }

  const target = mainGroup(root)

  if (target) {
    return mapGroups(root, (group) => (group.id === target.id ? { ...group, tabs: [...group.tabs, tab], active: tab.id } : group))
  }

  const group: PaneGroup = { type: 'group', id: newId(root, 'group'), tabs: [tab], active: tab.id }
  return { type: 'split', id: newId(root, 'split'), direction: 'row', sizes: [50, 50], children: [root, group] }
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
    id: newId(root, 'group'),
    tabs: [tab],
    active: tab.id,
  }

  const direction: 'row' | 'column' = zone === 'left' || zone === 'right' ? 'row' : 'column'
  const before = zone === 'left' || zone === 'top'
  const splitNode: PaneSplit = {
    type: 'split',
    id: newId(root, 'split'),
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

/** Moves the border between two neighbors. `share` is the part of their space that the first one gets, from 0 to 1. */
export function resizeSplit(root: PaneNode, firstId: string, secondId: string, share: number): PaneNode {
  if (root.type === 'group') {
    return root
  }

  const first = root.children.findIndex((child) => child.id === firstId)
  const second = root.children.findIndex((child) => child.id === secondId)

  if (first < 0 || second < 0) {
    return { ...root, children: root.children.map((child) => resizeSplit(child, firstId, secondId, share)) }
  }

  const sizes = [...root.sizes]
  const both = sizes[first]! + sizes[second]!
  const smallest = Math.min(MIN_SPLIT_SIZE, both / 2)
  sizes[first] = Math.max(smallest, Math.min(both - smallest, both * share))
  sizes[second] = both - sizes[first]
  return { ...root, sizes }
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
