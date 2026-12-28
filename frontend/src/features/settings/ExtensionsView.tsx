import { useEffect, useState } from 'react'
import { BookOpen, Cable, Puzzle, RefreshCw, Webhook } from 'lucide-react'
import { api } from '../../lib/api'
import type { SettingsSection } from './SettingsView'

const icons = { MCP: Cable, Skills: BookOpen, Plugins: Puzzle, Hooks: Webhook }
interface Extension {
  provider: string
  kind: keyof typeof icons
  name: string
  source: string
}

interface Props {
  projectId?: string
  open: (section: SettingsSection) => void
}

export function ExtensionsView({ projectId, open }: Props) {
  const [local, setLocal] = useState(false)
  const [provider, setProvider] = useState('All providers')
  const [query, setQuery] = useState('')
  const [refresh, setRefresh] = useState(0)
  const [result, setResult] = useState<{ key: string; rows: Extension[]; failed?: boolean }>()
  const project = local && projectId
  const url = '/api/providers/extensions' + (project ? '?projectId=' + encodeURIComponent(project) : '')
  const key = url + '#' + refresh
  useEffect(() => {
    let current = true
    void api<Extension[]>(url).then((rows) => {
      if (current) {
        setResult({ key, rows })
      }
    }).catch(() => {
      if (current) {
        setResult({ key, rows: [], failed: true })
      }
    })
    const reload = () => setRefresh((n) => n + 1)
    window.addEventListener('focus', reload)
    return () => {
      current = false
      window.removeEventListener('focus', reload)
    }
  }, [url, key])

  const ready = result?.key === key
  const rows = (ready ? result.rows : []).filter((row) =>
    (provider === 'All providers' || provider === row.provider) &&
    [row.name, row.source].some((value) => value.toLowerCase().includes(query.trim().toLowerCase())))
  const field = 'h-8 rounded-control border border-border bg-card px-2 text-ui'
  return (
    <section aria-label="Local extensions" className="flex flex-col gap-4 text-ui">
      <h2 className="text-heading font-semibold">Local extensions</h2>
      <p className="text-muted-foreground">Detected in CLI configuration. Discovery never enables tools or runs scripts. Workflow permissions are managed separately.</p>
      <div className="flex flex-wrap items-center gap-2">
        <select className={field} aria-label="Extension scope" value={project ? 'Project' : 'Global'} onChange={(e) => setLocal(e.target.value === 'Project')}>
          <option>Global</option><option disabled={!projectId}>Project</option>
        </select>
        <select className={field} aria-label="Filter provider" value={provider} onChange={(e) => setProvider(e.target.value)}>
          {['All providers', 'Claude', 'Codex', 'Gemini', 'Shared'].map((name) => <option key={name}>{name}</option>)}
        </select>
        <input className={field + ' min-w-0 flex-1'} aria-label="Search extensions" placeholder="Search extensions" value={query} onChange={(e) => setQuery(e.target.value)} />
        <button type="button" className={field} aria-label="Refresh extensions" onClick={() => setRefresh(refresh + 1)}><RefreshCw className="size-4" /></button>
      </div>
      {!ready ? <p role="status">Scanning…</p> : result.failed ? <p role="alert">Could not scan this location.</p> :
        (Object.keys(icons) as Array<keyof typeof icons>).map((kind) => {
          const Icon = icons[kind]
          const group = rows.filter((row) => row.kind === kind)
          return (
            <details open key={kind} className="border-b border-border pb-3">
              <summary className="cursor-pointer font-medium"><Icon className="mx-2 inline size-4" />{kind} · {group.length}</summary>
              {!group.length && <p className="pt-2 pl-9 text-meta text-muted-foreground">No matching entries detected</p>}
              {group.map((row) => (
                <div key={JSON.stringify(row)} className="flex flex-wrap items-center gap-2 pt-2 pl-9">
                  <span className="min-w-0 flex-1 truncate" title={row.name}>{row.name}</span>
                  <span className="text-meta text-muted-foreground">{row.provider}</span>
                  <code className="max-w-full truncate text-code" title={row.source}>{row.source}</code>
                </div>
              ))}
            </details>
          )
        })}
      <div className="flex flex-wrap gap-3 text-brand-text">
        <button type="button" onClick={() => open('global')}>Global defaults</button>
        {projectId && <><button type="button" onClick={() => open('tools')}>MCP permissions</button>
          <button type="button" onClick={() => open('skills')}>Project skills</button>
          <button type="button" onClick={() => open('hooks')}>Workflow hooks</button></>}
      </div>
    </section>
  )
}
