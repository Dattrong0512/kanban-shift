import { ApiError, api } from '../../lib/api'

type JiraConnectionStatus = 'disconnected' | 'connecting' | 'connected' | 'reconnectRequired' | 'error'

interface JiraSite {
  cloudId: string
  name: string
  url: string
}

export interface JiraConnection {
  status: JiraConnectionStatus
  authKind: 'oauth' | 'apiToken' | null
  accountEmail: string | null
  cloudId: string | null
  siteUrl: string | null
  sites: JiraSite[]
  authorizeUrl: string | null
  error: string | null
  lastTestedAt: number | null
}

export interface AcSource {
  kind: 'heading' | 'field' | 'none'
  fieldId?: string | null
  fieldName?: string | null
  headings?: string[] | null
}

export interface ProjectJiraSettings {
  jiraProjectKey: string | null
  requirementAuthors?: string[] | null
  acSource: AcSource
}

export interface JiraIssueSummary {
  key: string
  summary: string
  status: string | null
  issueType: string | null
  priority: string | null
  updated: string | null
}

export interface JiraSearchPage {
  issues: JiraIssueSummary[]
  nextPageToken: string | null
  isLast: boolean
}

export type BoardSourceView = 'activeSprint' | 'backlog' | 'openIssues'

export interface JiraVisibleProject {
  key: string
  name: string
}

export interface JiraBoardSource {
  projectKey: string
  view: BoardSourceView
  sourceUrl: string | null
  updatedAt: number
}

export interface BoardSourceIssueSummary extends JiraIssueSummary {
  alreadyOnBoard: boolean
}

export interface BoardSourcePreviewPage {
  issues: BoardSourceIssueSummary[]
  nextPageToken: string | null
  isLast: boolean
}

export interface JiraField {
  id: string
  name: string
  hasValue: boolean
}

type ImportOutcome = 'imported' | 'updated' | 'unchanged' | 'failed'

export interface ImportResult {
  issueKey: string
  outcome: ImportOutcome
  ticketId: string | null
  version: number | null
  error: string | null
  errorCode: string | null
}

export interface TicketCard {
  id: string
  issueKey: string
  title: string
  type: string | null
  priority: string | null
  labels: string[]
  jiraStatus: string | null
  column: string
  substate: string | null
  version: number
  acCount: number
  acFound: boolean
  lastActivityAt: number
}

export type AcState = 'active' | 'added' | 'modified' | 'removed'

interface AcceptanceCriterion {
  key: string
  text: string
  state: AcState
}

interface TicketVersion {
  number: number
  changeSummary: string | null
  createdAt: number
}

interface JiraLink {
  key: string
  summary: string | null
  status: string | null
  relation: string
}

export interface JiraComment {
  id: string
  author: string | null
  body: string
  created: string | null
}

export interface JiraCommentPage {
  comments: JiraComment[]
  startAt: number
  total: number
  isLast: boolean
}

export interface TicketDetail {
  id: string
  projectId: string
  issueKey: string
  title: string
  type: string | null
  priority: string | null
  labels: string[]
  jiraStatus: string | null
  jiraUrl: string | null
  column: string
  substate: string | null
  version: number
  description: string
  acFound: boolean
  acceptanceCriteria: AcceptanceCriterion[]
  versions: TicketVersion[]
  lastRefreshedAt: number | null
  createdAt: number
  links: JiraLink[]
  commentCount: number
}

const enc = encodeURIComponent

export const getJiraConnection = () => api<JiraConnection>('/api/jira/connection')

/** OAuth scopes KanbanShift asks Atlassian for (read-only by default). */
export interface JiraPermissions {
  scopes: string[]
  readOnly: boolean
}

export const getJiraPermissions = () => api<JiraPermissions>('/api/jira/permissions')
export const startJiraOAuth = () => api<JiraConnection>('/api/jira/connection/oauth', { method: 'POST' })
export const cancelJiraConnect = () => api<JiraConnection>('/api/jira/connection/cancel', { method: 'POST' })
export const connectJiraApiToken = (email: string, token: string, siteUrl: string | null) =>
  api<JiraConnection>('/api/jira/connection/api-token', { method: 'POST', body: { email, token, siteUrl } })
export const testJiraConnection = () => api<JiraConnection>('/api/jira/connection/test', { method: 'POST' })
export const selectJiraSite = (cloudId: string) => api<JiraConnection>('/api/jira/connection/site', { method: 'PUT', body: { cloudId } })
export const disconnectJira = () => api<void>('/api/jira/connection', { method: 'DELETE' })

export const searchJira = (jql: string, nextPageToken: string | null, maxResults = 25) =>
  api<JiraSearchPage>('/api/jira/search', { method: 'POST', body: { jql, nextPageToken, maxResults } })
export const listIssueFields = (issueKey: string) => api<JiraField[]>(`/api/jira/issues/${enc(issueKey)}/fields`)

export const getProjectJiraSettings = (projectId: string) => api<ProjectJiraSettings>(`/api/projects/${enc(projectId)}/jira`)
export const saveProjectJiraSettings = (projectId: string, settings: ProjectJiraSettings) =>
  api<ProjectJiraSettings>(`/api/projects/${enc(projectId)}/jira`, { method: 'PUT', body: settings })

export const listJiraProjects = (projectId: string) => api<JiraVisibleProject[]>(`/api/projects/${enc(projectId)}/jira/projects`)
export const resolveJiraBoardSource = (projectId: string, url: string) =>
  api<{ projectKey: string }>(`/api/projects/${enc(projectId)}/jira/board-source/resolve`, { method: 'POST', body: { url } })
export const getJiraBoardSource = async (projectId: string): Promise<JiraBoardSource | null> => {
  try {
    const source = await api<JiraBoardSource | null>(`/api/projects/${enc(projectId)}/jira/board-source`)
    return source ?? null
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) {
      return null
    }

    throw error
  }
}
export const saveJiraBoardSource = (
  projectId: string,
  body: { projectKey: string; view: BoardSourceView; sourceUrl?: string | null },
) => api<JiraBoardSource>(`/api/projects/${enc(projectId)}/jira/board-source`, { method: 'PUT', body })
export const previewJiraBoardSource = (projectId: string, cursor: string | null = null) =>
  api<BoardSourcePreviewPage>(`/api/projects/${enc(projectId)}/jira/board-source/preview`, { method: 'POST', body: { cursor } })

export const listTickets = (projectId: string) => api<TicketCard[]>(`/api/projects/${enc(projectId)}/tickets`)
export const importTickets = (projectId: string, issueKeys: string[]) =>
  api<ImportResult[]>(`/api/projects/${enc(projectId)}/tickets/import`, { method: 'POST', body: { issueKeys } })
export const getTicket = (ticketId: string) => api<TicketDetail>(`/api/tickets/${enc(ticketId)}`)
export const refreshTicket = (ticketId: string) => api<ImportResult>(`/api/tickets/${enc(ticketId)}/refresh`, { method: 'POST' })
export const getTicketComments = (ticketId: string, startAt = 0) =>
  api<JiraCommentPage>(`/api/tickets/${enc(ticketId)}/comments?startAt=${startAt}`)
export const removeTicket = (ticketId: string) => api<void>(`/api/tickets/${enc(ticketId)}`, { method: 'DELETE' })

/** Default JQL for a project: its open issues, most recently updated first. */
export function defaultJql(projectKey: string | null) {
  return projectKey ? `project = ${projectKey} AND statusCategory != Done ORDER BY updated DESC` : 'assignee = currentUser() ORDER BY updated DESC'
}
