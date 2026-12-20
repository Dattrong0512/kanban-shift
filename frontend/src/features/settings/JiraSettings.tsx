import type { Realtime } from '../../lib/realtime'
import { JiraConnectPanel } from '../jira/JiraConnectPanel'

interface Props {
  realtime: Realtime | null
}

/** Settings -> Jira: the Atlassian connection and the permissions it grants. Project rules live in the Jira view. */
export function JiraSettings({ realtime }: Props) {
  return (
    <div className="flex flex-col gap-5">
      <JiraConnectPanel realtime={realtime} />
    </div>
  )
}
