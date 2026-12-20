export type CheckState = 'ok' | 'warning' | 'missing' | 'error'

export interface EnvironmentCheck {
  id: string
  label: string
  state: CheckState
  summary: string
  detail?: string | null
  fix?: string | null
}

interface PendingProject {
  path: string
  repoRoot: string | null
  branch: string | null
  alreadyAdded: boolean
  existingProjectId: string | null
}

export interface OnboardingState {
  checks: EnvironmentCheck[]
  healthy: boolean
  projectCount?: number
  pendingProject: PendingProject | null
}

export interface Project {
  id: string
  name: string
  repoPath: string
  currentBranch: string | null
  inSyncedFolder: boolean
  createdAt: number
  lastOpenedAt: number | null
  defaultBaseBranch?: string | null
}
