import { api } from '../../lib/api'
import type { OnboardingState, Project } from '../../lib/types'

export const getLaunch = () => api<Pick<OnboardingState, 'pendingProject'>>('/api/launch')
export const getOnboarding = async (): Promise<OnboardingState> => {
  const [launch, report] = await Promise.all([
    getLaunch(),
    api<Pick<OnboardingState, 'checks' | 'healthy'>>('/api/onboarding/checks'),
  ])
  return { ...launch, ...report }
}
export const listProjects = () => api<Project[]>('/api/projects')
export const addProject = (path: string) => api<Project>('/api/projects', { method: 'POST', body: { path } })
export const removeProject = (id: string) => api<void>(`/api/projects/${encodeURIComponent(id)}`, { method: 'DELETE' })
export const markProjectOpened = (id: string) => api<void>(`/api/projects/${encodeURIComponent(id)}/open`, { method: 'POST' })
export const updateProjectDefaultBaseBranch = (id: string, defaultBaseBranch: string | null) =>
  api<Project>(`/api/projects/${encodeURIComponent(id)}/default-base-branch`, {
    method: 'PUT',
    body: { defaultBaseBranch },
  })
export const dismissSuggestion = () => api<void>('/api/onboarding/dismiss-suggestion', { method: 'POST' })
export const pickFolder = () => api<{ path: string | null }>('/api/system/pick-folder', { method: 'POST' })
