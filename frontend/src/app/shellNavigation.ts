import type { KeyboardEvent as ReactKeyboardEvent } from 'react'
import { Activity, BarChart3, Brain, KanbanSquare, MessageSquare, Settings, Ticket, type LucideIcon } from 'lucide-react'
import type { SettingsSection } from '../features/settings/SettingsView'

export type PrimaryView = 'chat' | 'jira' | 'board' | 'agents' | 'usage' | 'settings'
export type View = PrimaryView | 'memory'

export interface NavItem<T extends View = View> {
  id: T
  label: string
  icon: LucideIcon
}

/** Top primary destinations (4 items). */
export const TOP_NAV: readonly NavItem<PrimaryView>[] = [
  { id: 'chat', label: 'Chat', icon: MessageSquare },
  { id: 'jira', label: 'Jira', icon: Ticket },
  { id: 'board', label: 'Board', icon: KanbanSquare },
  { id: 'agents', label: 'Agents', icon: Activity },
]

/** Bottom pinned primary destinations (2 items). */
export const BOTTOM_NAV: readonly NavItem<PrimaryView>[] = [
  { id: 'usage', label: 'Usage', icon: BarChart3 },
  { id: 'settings', label: 'Settings', icon: Settings },
]

export const SETTINGS_NAV: NavItem<'settings'> = BOTTOM_NAV[1] as NavItem<'settings'>

/** Exactly 6 primary destinations: Chat, Jira, Board, Agents; Usage and Settings pinned below. */
export const ALL_NAV: readonly NavItem<PrimaryView>[] = [...TOP_NAV, ...BOTTOM_NAV]

/** Contextual / deep-link-only destination (not in the 6 primary sidebar items). */
export const MEMORY_NAV: NavItem<'memory'> = {
  id: 'memory',
  label: 'Memory',
  icon: Brain,
}

export const ALL_DESTINATIONS: readonly NavItem[] = [...ALL_NAV, MEMORY_NAV]

export const DEFAULT_VIEW: View = 'chat'

const VALID_VIEWS: ReadonlySet<string> = new Set(ALL_DESTINATIONS.map((item) => item.id))

const VALID_SETTINGS_SECTIONS: ReadonlySet<string> = new Set([
  'general',
  'providers',
  'jira',
  'extensions',
  'global',
  'agent',
  'skills',
  'hooks',
  'tools',
  'permissions',
  'verification',
  'browserQa',
  'memory',
  'automation',
  'storage',
  'updates',
  'diagnostics',
])

export function isValidView(value: string | null | undefined): value is View {
  if (!value) {
    return false
  }

  return VALID_VIEWS.has(value.trim().toLowerCase())
}

function normalizeView(value: string | null | undefined): View | null {
  if (!value) {
    return null
  }

  const normalized = value.trim().toLowerCase()
  return VALID_VIEWS.has(normalized) ? (normalized as View) : null
}

function normalizeSettingsSection(value: string | null | undefined): SettingsSection | null {
  if (!value) {
    return null
  }

  const trimmed = value.trim()

  if (VALID_SETTINGS_SECTIONS.has(trimmed)) {
    return trimmed as SettingsSection
  }

  const lower = trimmed.toLowerCase()

  if (lower === 'browserqa') {
    return 'browserQa'
  }

  return VALID_SETTINGS_SECTIONS.has(lower) ? (lower as SettingsSection) : null
}

export interface DeepLinkTarget {
  view: View
  ticketId: string | null
  settingsSection: SettingsSection | null
}

export interface LocationLike {
  search?: string
  hash?: string
}

/** Parses valid deep links from query params or hash routes. Returns null for empty or unrecognized inputs. */
export function resolveDeepLink(location: LocationLike | null | undefined): DeepLinkTarget | null {
  if (!location) {
    return null
  }

  const search = location.search ?? ''
  const hash = location.hash ?? ''

  if (search) {
    const params = new URLSearchParams(search.startsWith('?') ? search : `?${search}`)
    const queryView = normalizeView(params.get('view'))
    const queryTicket = params.get('ticket')?.trim() || null
    const querySection = normalizeSettingsSection(params.get('section'))

    if (queryView) {
      return {
        view: queryView,
        ticketId: queryTicket,
        settingsSection: queryView === 'settings' ? querySection : null,
      }
    }

    if (queryTicket) {
      return {
        view: 'board',
        ticketId: queryTicket,
        settingsSection: null,
      }
    }
  }

  if (hash) {
    const cleaned = hash.replace(/^#\/?/, '').trim()

    if (!cleaned) {
      return null
    }

    const [pathPart] = cleaned.split('?')
    const segments = (pathPart ?? '').split('/').filter(Boolean)

    if (segments.length === 0) {
      return null
    }

    const head = segments[0]!.toLowerCase()

    if ((head === 'tickets' || head === 'ticket') && segments[1]) {
      return {
        view: 'board',
        ticketId: decodeURIComponent(segments[1]),
        settingsSection: null,
      }
    }

    const hashView = normalizeView(head)

    if (!hashView) {
      return null
    }

    const settingsSection = hashView === 'settings' ? normalizeSettingsSection(segments[1]) : null

    return {
      view: hashView,
      ticketId: null,
      settingsSection,
    }
  }

  return null
}

export function resolveInitialView(explicitInitialView: View | undefined, location?: LocationLike | null): View {
  if (explicitInitialView && isValidView(explicitInitialView)) {
    return explicitInitialView
  }

  const target = resolveDeepLink(location ?? (typeof window !== 'undefined' ? window.location : null))
  return target?.view ?? DEFAULT_VIEW
}

export function navItemFor(view: View): NavItem {
  return ALL_DESTINATIONS.find((item) => item.id === view) ?? ALL_NAV[0]!
}

/** Roving ArrowUp/ArrowDown/Home/End focus handler across primary nav buttons within the sidebar or rail container. */
export function handlePrimaryNavKeyDown(event: ReactKeyboardEvent<HTMLElement>): void {
  if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp' && event.key !== 'Home' && event.key !== 'End') {
    return
  }

  const target = event.target as HTMLElement | null
  const scope = target?.closest('[data-shell-nav-root]')

  if (!scope) {
    return
  }

  const items = Array.from(scope.querySelectorAll<HTMLButtonElement>('button[data-primary-nav="true"]:not([disabled])'))

  if (items.length === 0) {
    return
  }

  const index = items.indexOf(target as HTMLButtonElement)

  if (index === -1) {
    return
  }

  event.preventDefault()

  if (event.key === 'Home') {
    items[0]?.focus()
    return
  }

  if (event.key === 'End') {
    items[items.length - 1]?.focus()
    return
  }

  const delta = event.key === 'ArrowDown' ? 1 : -1
  const next = (index + delta + items.length) % items.length
  items[next]?.focus()
}
