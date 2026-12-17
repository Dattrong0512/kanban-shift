import { useEffect, useState, type FormEvent } from 'react'
import { CheckCircle2, Loader2, Save, XCircle } from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, FIELD_INPUT_CLASS, Field } from '../../components'
import { apiErrorMessage, isReauthError } from '../../lib/api'
import {
  getProjectJiraSettings,
  listIssueFields,
  saveProjectJiraSettings,
  type AcSource,
  type JiraConnection,
  type JiraField,
  type ProjectJiraSettings,
} from '../../lib/jira'
import type { Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { JiraConnectPanel } from '../jira/JiraConnectPanel'

interface Props {
  project: Project | null
  realtime: Realtime | null
}

/** Settings -> Jira: Atlassian Remote MCP connection and per-project Jira extraction rules. */
export function JiraSettings({ project, realtime }: Props) {
  const [connection, setConnection] = useState<JiraConnection | null>(null)
  const [refreshToken, setRefreshToken] = useState(0)
  const [settings, setSettings] = useState<ProjectJiraSettings | null>(null)
  const projectId = project?.id ?? null

  useEffect(() => {
    if (!projectId) {
      return undefined
    }

    let cancelled = false

    getProjectJiraSettings(projectId)
      .then((s) => {
        if (!cancelled) {
          setSettings(s)
        }
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [projectId])

  const handleReauthRequired = () => {
    setRefreshToken((n) => n + 1)
  }

  return (
    <div className="flex flex-col gap-5">
      <JiraConnectPanel realtime={realtime} onConnectionChange={setConnection} refreshToken={refreshToken} />
      {project && settings && connection?.status === 'connected' ? (
        <ProjectJiraCard
          key={project.id}
          projectId={project.id}
          projectName={project.name}
          settings={settings}
          onSaved={setSettings}
          onReauthRequired={handleReauthRequired}
        />
      ) : (
        <Card as="section" aria-label="Project Jira settings" padding="none">
          <CardHeader>
            <div className="flex flex-col gap-0.5">
              <CardTitle serif>Project Jira settings</CardTitle>
              <p className="text-[13px] text-muted-foreground">Configure default project key, acceptance criteria source, and requirement authors.</p>
            </div>
          </CardHeader>
          <div className="p-4 text-[14px] text-muted-foreground">
            {!project ? 'Select a project to configure project-specific Jira settings.' : 'Connect Atlassian above to configure project Jira settings.'}
          </div>
        </Card>
      )}
    </div>
  )
}

function ProjectJiraCard({
  projectId,
  projectName,
  settings,
  onSaved,
  onReauthRequired,
}: {
  projectId: string
  projectName: string
  settings: ProjectJiraSettings
  onSaved: (s: ProjectJiraSettings) => void
  onReauthRequired: () => void
}) {
  const [key, setKey] = useState(settings.jiraProjectKey ?? '')
  const [authors, setAuthors] = useState(settings.requirementAuthors?.join(', ') ?? '')
  const [source, setSource] = useState<AcSource>(settings.acSource)
  const [sample, setSample] = useState('')
  const [fields, setFields] = useState<JiraField[] | null>(null)
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)

  const save = async (e: FormEvent) => {
    e.preventDefault()
    setBusy(true)
    setFailure(null)
    setNotice(null)

    try {
      const saved = await saveProjectJiraSettings(projectId, {
        jiraProjectKey: key.trim() || null,
        acSource: source,
        requirementAuthors: authors
          .split(',')
          .map((id) => id.trim())
          .filter(Boolean),
      })
      onSaved(saved)
      setKey(saved.jiraProjectKey ?? '')
      setSource(saved.acSource)
      setNotice('Saved.')
    } catch (err) {
      setFailure(apiErrorMessage(err, 'Could not save the Jira settings.'))
    } finally {
      setBusy(false)
    }
  }

  const loadFields = async () => {
    setFailure(null)

    try {
      setFields(await listIssueFields(sample.trim().toUpperCase()))
    } catch (err) {
      if (isReauthError(err)) {
        onReauthRequired()
      }

      setFailure(apiErrorMessage(err, 'Could not read that issue.'))
    }
  }

  return (
    <Card as="section" aria-label="Project Jira settings" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Project Jira settings</CardTitle>
          <p className="text-[13px] text-muted-foreground">Configure Jira mapping and acceptance criteria rules for {projectName}.</p>
        </div>
      </CardHeader>
      <div className="p-4">
        <form onSubmit={(e) => void save(e)} className="flex flex-col gap-3.5" aria-label="Project Jira settings">
          <div className="grid gap-3 sm:grid-cols-[160px_1fr]">
            <Field label="Jira project key">
              <input className={`${FIELD_INPUT_CLASS} font-mono uppercase`} placeholder="PROJ" value={key} onChange={(e) => setKey(e.target.value)} />
            </Field>
            <Field label="Acceptance criteria come from">
              <select
                className={FIELD_INPUT_CLASS}
                value={source.kind}
                onChange={(e) => setSource({ kind: e.target.value as AcSource['kind'], headings: null, fieldId: null, fieldName: null })}
              >
                <option value="heading">A heading in the description</option>
                <option value="field">A Jira custom field</option>
                <option value="none">Nowhere (propose AC later)</option>
              </select>
            </Field>
          </div>

          <Field
            label="Requirement authors (Jira account IDs, comma separated)"
            hint="Comments from these accounts or starting with [REQ] update requirements on refresh."
          >
            <input className={FIELD_INPUT_CLASS} value={authors} onChange={(e) => setAuthors(e.target.value)} />
          </Field>

          {source.kind === 'heading' && (
            <Field label="Heading names (comma separated)">
              <input
                className={FIELD_INPUT_CLASS}
                value={(source.headings ?? []).join(', ')}
                placeholder="Acceptance Criteria, AC"
                onChange={(e) =>
                  setSource({
                    ...source,
                    headings: e.target.value
                      .split(',')
                      .map((h) => h.trim())
                      .filter((h) => h.length > 0),
                  })
                }
              />
            </Field>
          )}

          {source.kind === 'field' && (
            <div className="flex flex-wrap items-end gap-2.5">
              <Field label="Sample issue" className="w-36">
                <input className={`${FIELD_INPUT_CLASS} font-mono uppercase`} placeholder="PROJ-1" value={sample} onChange={(e) => setSample(e.target.value)} />
              </Field>
              <Button variant="secondary" disabled={sample.trim().length === 0} onClick={() => void loadFields()}>
                Load fields
              </Button>
              <Field label="Field" className="min-w-[240px] flex-1">
                <select
                  className={FIELD_INPUT_CLASS}
                  value={source.fieldId ?? ''}
                  onChange={(e) => {
                    const f = fields?.find((x) => x.id === e.target.value)
                    setSource({ kind: 'field', fieldId: e.target.value || null, fieldName: f?.name ?? null })
                  }}
                >
                  <option value="">{fields ? 'Choose a field…' : source.fieldName ? `${source.fieldName} (${source.fieldId})` : 'Load fields first'}</option>
                  {source.fieldId && !fields && <option value={source.fieldId}>{source.fieldName ?? source.fieldId}</option>}
                  {fields?.map((f) => (
                    <option key={f.id} value={f.id}>
                      {f.name} ({f.id}){f.hasValue ? '' : ' — empty on sample'}
                    </option>
                  ))}
                </select>
              </Field>
            </div>
          )}

          {failure && (
            <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
              <XCircle aria-hidden="true" className="size-4 shrink-0" />
              <span>{failure}</span>
            </p>
          )}

          <div className="flex items-center gap-3">
            <Button type="submit" variant="primary" disabled={busy}>
              {busy ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <Save aria-hidden="true" className="size-4" />}
              Save settings
            </Button>
            {notice && (
              <span role="status" className="flex items-center gap-1.5 text-[13px] text-success">
                <CheckCircle2 aria-hidden="true" className="size-4" />
                <span>{notice}</span>
              </span>
            )}
          </div>
        </form>
      </div>
    </Card>
  )
}
