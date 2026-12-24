import type { QaApplication, QaSelection } from './browserQaApi'

/** The ticked boxes: "application/account" or "application/guest". */
export type QaTicks = ReadonlySet<string>

const GUEST = 'guest'
const storageKey = (projectId: string) => `kanbanshift.qaSelection.${projectId}`

export const tickOf = (applicationId: string, accountId: string | null) => `${applicationId}/${accountId ?? GUEST}`

/** All accounts of an application, or a guest when it has none. This is what its own checkbox turns on. */
export function defaultTicks(application: QaApplication): string[] {
  return application.accounts.length > 0 ? application.accounts.map((a) => tickOf(application.id, a.id)) : [tickOf(application.id, null)]
}

export const ticksOf = (application: QaApplication) => [...application.accounts.map((a) => tickOf(application.id, a.id)), tickOf(application.id, null)]

/** The last choice of this project without accounts that are gone. The first time: the first application. */
export function loadTicks(projectId: string, applications: QaApplication[]): QaTicks {
  const possible = new Set(applications.flatMap(ticksOf))

  try {
    const saved: unknown = JSON.parse(localStorage.getItem(storageKey(projectId)) ?? 'null')

    if (Array.isArray(saved)) {
      const known = saved.filter((key): key is string => typeof key === 'string' && possible.has(key))

      if (known.length > 0) {
        return new Set(known)
      }
    }
  } catch {
    // Storage is off or holds something else: start again.
  }

  return new Set(applications[0] ? defaultTicks(applications[0]) : [])
}

export function saveTicks(projectId: string, ticks: QaTicks): void {
  try {
    localStorage.setItem(storageKey(projectId), JSON.stringify([...ticks]))
  } catch {
    // The choice is only not remembered.
  }
}

export function selectionOf(applications: QaApplication[], ticks: QaTicks): QaSelection[] {
  return applications
    .map((app) => ({
      id: app.id,
      accountIds: app.accounts.filter((a) => ticks.has(tickOf(app.id, a.id))).map((a) => a.id),
      guest: ticks.has(tickOf(app.id, null)),
    }))
    .filter((s) => s.guest || s.accountIds.length > 0)
}

export const countCombinations = (selection: QaSelection[]) => selection.reduce((sum, s) => sum + s.accountIds.length + (s.guest ? 1 : 0), 0)
