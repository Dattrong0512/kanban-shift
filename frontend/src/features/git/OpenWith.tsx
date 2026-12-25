import { useEffect, useState } from 'react'
import { ExternalLink } from 'lucide-react'
import { api } from '../../lib/api'

export interface OpenApp {
  id: string
  name: string
}

let apps: Promise<OpenApp[]> | null = null

/** Asks once per page; a failed answer is asked again. */
function loadApps(): Promise<OpenApp[]> {
  apps ??= api<OpenApp[]>('/api/open-with').catch((error: unknown) => {
    apps = null
    throw error
  })
  return apps
}

export function resetOpenApps(): void {
  apps = null
}

interface Props {
  path: string
  onOpen: (path: string, app: string) => void
}

/** Opens a file in a program of this computer. A native list, so the edge of the file card cannot cut it off. */
export function OpenWith({ path, onOpen }: Props) {
  const [list, setList] = useState<readonly OpenApp[]>([])

  useEffect(() => {
    let active = true
    loadApps().then(
      (found) => {
        if (active) {
          setList(found)
        }
      },
      () => undefined,
    )
    return () => {
      active = false
    }
  }, [])

  return (
    <span className="relative inline-flex h-6 shrink-0 items-center rounded-control text-muted-foreground transition-colors duration-150 ease-out focus-within:outline-2 focus-within:outline-ring hover:bg-muted hover:text-foreground">
      <ExternalLink aria-hidden="true" className="pointer-events-none absolute left-1.5 size-3.5" />
      <select
        aria-label={`Open ${path} with`}
        title="Open this file in another application"
        value=""
        onChange={(e) => onOpen(path, e.target.value)}
        className="h-6 w-6.5 cursor-pointer appearance-none bg-transparent pl-6.5 pr-0 @3xl:w-auto @3xl:pl-6 @3xl:pr-1.5 font-sans text-meta font-medium outline-none"
      >
        <option value="" disabled hidden>
          Open with
        </option>
        {list.map((app) => (
          <option key={app.id} value={app.id} className="bg-card text-foreground">
            {app.name}
          </option>
        ))}
      </select>
    </span>
  )
}
