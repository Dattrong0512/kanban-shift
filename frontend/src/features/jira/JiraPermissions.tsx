import { useEffect, useState } from 'react'
import { ShieldCheck } from 'lucide-react'
import { Disclosure } from '../../components/Disclosure'
import { getJiraPermissions, type JiraPermissions as Permissions } from '../../lib/jira'

const SCOPE_LABELS: Record<string, string> = {
  'read:me': 'Read your Atlassian profile',
  'read:account': 'Read your account name and email',
  offline_access: 'Stay connected without signing in again',
  'read:jira:agent-interface': 'Read Jira issues, projects and boards',
  'search:jira:agent-interface': 'Search Jira issues',
  'read:confluence:agent-interface': 'Read Confluence pages',
  'search:confluence:agent-interface': 'Search Confluence',
}

/** Lists the Atlassian OAuth scopes KanbanShift requests, so the user sees it only asks to read. */
export function JiraPermissions() {
  const [permissions, setPermissions] = useState<Permissions | null>(null)

  useEffect(() => {
    let active = true

    getJiraPermissions()
      .then((next) => {
        if (active) {
          setPermissions(next && Array.isArray(next.scopes) ? next : null)
        }
      })
      .catch(() => {
        if (active) {
          setPermissions(null)
        }
      })

    return () => {
      active = false
    }
  }, [])

  if (!permissions) {
    return null
  }

  const title = permissions.readOnly ? 'Permissions: read-only' : 'Permissions'

  return (
    <Disclosure title={title} summary={`${permissions.scopes.length}`} defaultOpen>
      <ul aria-label="Requested Atlassian permissions" className="flex flex-col gap-1 text-[13px]">
        {permissions.scopes.map((scope) => (
          <li key={scope} className="flex items-start gap-1.5">
            <ShieldCheck aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-success" />
            <span>
              {SCOPE_LABELS[scope] ?? scope} <span className="font-mono text-[12px] text-muted-foreground">{scope}</span>
            </span>
          </li>
        ))}
      </ul>
      {permissions.readOnly && (
        <p className="mt-2 text-[12px] text-muted-foreground">
          No write permissions: KanbanShift never creates, edits, transitions or comments on Jira issues.
        </p>
      )}
    </Disclosure>
  )
}
