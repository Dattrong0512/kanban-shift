// Reserve 18 terminal rows at 20px plus tabs, resize grip, padding, and the info strip.
export function defaultDockHeight(viewportHeight: number): number {
  return Math.min(760, Math.max(448, Math.round(viewportHeight * 0.45)))
}

export const DOCK = {
  min: 120,
  max: 760,
  get initial() {
    return defaultDockHeight(window.innerHeight)
  },
  collapsedHeight: 40,
} as const
export const ACTIVITY_TAB_ID = 'activity'
export const LOGS_TAB_ID = 'logs'

export const DOCK_STORAGE_PREFIX = 'kanbanshift.dock.'

export interface PersistedDockState {
  height?: number
  collapsed?: boolean
  activeTab?: string
}

function storageKey(projectId: string): string {
  return `${DOCK_STORAGE_PREFIX}${projectId}`
}

export function clampDockHeight(value: number): number {
  if (!Number.isFinite(value)) {
    return DOCK.initial
  }

  return Math.max(DOCK.min, Math.min(DOCK.max, Math.round(value)))
}

/** Loads persisted dock height, collapsed state, and active tab id for a project from localStorage (B26). */
export function loadPersistedDockState(projectId: string | null): PersistedDockState {
  if (!projectId) {
    return {}
  }

  try {
    const raw = localStorage.getItem(storageKey(projectId))

    if (!raw) {
      return {}
    }

    const parsed = JSON.parse(raw) as Record<string, unknown>

    if (!parsed || typeof parsed !== 'object') {
      return {}
    }

    const result: PersistedDockState = {}

    if (typeof parsed.height === 'number' && Number.isFinite(parsed.height)) {
      result.height = clampDockHeight(parsed.height)
    }

    if (typeof parsed.collapsed === 'boolean') {
      result.collapsed = parsed.collapsed
    }

    if (typeof parsed.activeTab === 'string' && parsed.activeTab.trim().length > 0) {
      result.activeTab = parsed.activeTab.trim()
    }

    return result
  } catch {
    return {}
  }
}

/** Merges and saves dock layout/tab state for a project in localStorage (B26). */
export function savePersistedDockState(projectId: string | null, patch: PersistedDockState): void {
  if (!projectId) {
    return
  }

  try {
    const current = loadPersistedDockState(projectId)
    const next: PersistedDockState = {
      ...current,
      ...patch,
    }

    if (next.height !== undefined) {
      next.height = clampDockHeight(next.height)
    }

    localStorage.setItem(storageKey(projectId), JSON.stringify(next))
  } catch {
    // Storage unavailable (private browsing or quota exceeded).
  }
}
