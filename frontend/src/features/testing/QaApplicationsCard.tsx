import { useCallback, useEffect, useRef, useState } from 'react'
import { CheckCircle2, Loader2, Pencil, Plus, Sparkles, Trash2 } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtime } from '../../lib/realtime'
import { Button, Card, CardHeader, CardTitle, Chip } from '../../shared/ui'
import { FormFeedback } from '../../shared/ui/FormFeedback'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { AgentActivityLog } from '../agents/AgentActivityLog'
import { useAgentActivity } from '../agents/agentActivity'
import {
  deleteQaApplication,
  detectQaApplications,
  getQaProject,
  installQa,
  type QaApplication,
  type QaProject,
  type QaSuggestion,
} from './browserQaApi'
import { QaApplicationForm } from './QaApplicationForm'

const HEAD = 'px-2 py-2 text-left font-semibold'
const CELL = 'px-2 py-2 align-middle'

type Open = { application: QaApplication | null; suggestion: QaSuggestion | null; key: number }

/** Settings → AI agent → Browser QA: the applications of a project. */
export function QaApplicationsCard({ projectId }: { projectId: string }) {
  const [project, setProject] = useState<QaProject | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [installing, setInstalling] = useState(false)
  const [detecting, setDetecting] = useState<number | null>(null)
  const activity = useAgentActivity({ realtime: useRealtime(), id: detecting === null ? null : `detect-${projectId}`, kind: 'activity', projectId })
  const [found, setFound] = useState<QaSuggestion[] | null>(null)
  const [open, setOpen] = useState<Open | null>(null)
  const [deleting, setDeleting] = useState<QaApplication | null>(null)
  const detection = useRef<AbortController | null>(null)
  const askedToInstall = useRef(false)

  const install = useCallback(async () => {
    setInstalling(true)
    setError(null)

    try {
      const setup = await installQa()
      setProject((old) => old && { ...old, setup })
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not install the Playwright CLI.'))
    } finally {
      setInstalling(false)
    }
  }, [])

  const load = useCallback(
    () =>
      getQaProject(projectId)
        .then((next) => {
          setProject(next)

          // The first visit prepares everything, so the first run does not have to wait.
          if (!next.setup.cliFound && next.setup.nodeFound && !askedToInstall.current) {
            askedToInstall.current = true
            void install()
          }
        })
        .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load Browser QA.'))),
    [projectId, install],
  )

  useEffect(() => {
    void load()
    return () => detection.current?.abort()
  }, [load])

  const detect = async () => {
    const controller = new AbortController()
    detection.current = controller
    setDetecting(Date.now())
    setError(null)
    setFound(null)

    try {
      setFound(await detectQaApplications(projectId, controller.signal))
    } catch (e) {
      if (!controller.signal.aborted) {
        setError(apiErrorMessage(e, 'Could not look for applications.'))
      }
    } finally {
      setDetecting(null)
    }
  }

  const show = (application: QaApplication | null, suggestion: QaSuggestion | null = null) => setOpen({ application, suggestion, key: Date.now() })

  if (!project) {
    return <FormFeedback error={error} />
  }

  const { setup, applications } = project
  const known = new Set(applications.map((a) => `${a.workingDirectory}\n${a.url}`))
  const fresh = found?.filter((s) => !known.has(`${s.workingDirectory}\n${s.url}`)) ?? []

  return (
    <div className="flex flex-col gap-4">
      <Card as="section" aria-label="Browser QA applications" padding="none">
        <CardHeader className="flex-wrap">
          <div className="flex min-w-0 flex-col gap-0.5">
            <CardTitle serif>Browser QA</CardTitle>
            <p className="text-ui text-muted-foreground">The applications of this project that an agent can test in a browser.</p>
          </div>
          <div className="flex shrink-0 flex-wrap items-center gap-2">
            <Button
              variant="secondary"
              onClick={() => {
                if (detecting !== null) {
                  detection.current?.abort()
                } else {
                  void detect()
                }
              }}
            >
              {detecting !== null ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <Sparkles aria-hidden="true" className="size-4" />}
              {detecting !== null ? 'Stop looking' : 'Detect with AI'}
            </Button>
            <Button variant="primary" onClick={() => show(null)}>
              <Plus aria-hidden="true" className="size-4" />
              Add application
            </Button>
          </div>
        </CardHeader>

        <div className="flex flex-col gap-4 p-4">
          <div className="flex flex-wrap items-center gap-2 text-ui text-muted-foreground">
            {installing ? (
              <span role="status">
                <Chip tone="running" icon={Loader2} spin>
                  Installing {setup.cliPackage}
                </Chip>
              </span>
            ) : setup.cliFound ? (
              <Chip tone="success" icon={CheckCircle2}>
                Playwright CLI {setup.cliVersion ?? ''} is ready
              </Chip>
            ) : setup.nodeFound ? (
              <Button variant="secondary" onClick={() => void install()}>
                Install {setup.cliPackage}
              </Button>
            ) : (
              <span>Browser QA needs Node.js 20 or newer. Install it from nodejs.org and restart KanbanShift.</span>
            )}
            {!setup.browser && <span>The first run downloads a browser, because this computer has no Edge or Chrome.</span>}
          </div>
          <FormFeedback error={error} />
          {detecting !== null && (
            <div className="flex flex-col gap-2">
              <p className="text-ui text-muted-foreground">An agent reads the repository and looks for applications. This can take a few minutes.</p>
              <AgentActivityLog activity={activity} startedAt={detecting} />
            </div>
          )}

          {found && fresh.length === 0 && <p className="text-ui text-foreground">No other web application was found.</p>}
          {fresh.length > 0 && (
            <section aria-label="Found applications" className="flex flex-col gap-2">
              <h3 className="text-ui font-semibold text-foreground">Found in the repository</h3>
              <ul className="flex flex-col gap-2">
                {fresh.map((s) => (
                  <li key={`${s.workingDirectory}\n${s.url}`} className="flex flex-wrap items-center gap-3 rounded-card border border-border bg-surface px-3 py-2 text-ui">
                    <div className="flex min-w-0 flex-1 flex-col gap-0.5">
                      <span className="font-semibold text-foreground">{s.name}</span>
                      <code className="font-mono text-code break-all text-foreground">{s.startCommand}</code>
                      <span className="text-meta text-muted-foreground">
                        {s.url}
                        {s.reason ? ` · ${s.reason}` : ''}
                      </span>
                    </div>
                    <Button variant="secondary" onClick={() => show(null, s)}>
                      Review and add
                    </Button>
                  </li>
                ))}
              </ul>
            </section>
          )}

          {applications.length === 0 ? (
            <p className="text-ui text-muted-foreground">No applications yet. Let the AI find them, or add one.</p>
          ) : (
            <div className="overflow-x-auto">
              <table className="w-full border-collapse text-ui text-foreground">
                <caption className="sr-only">Applications</caption>
                <thead className="border-b border-border text-meta text-muted-foreground">
                  <tr>
                    <th scope="col" className={HEAD}>Application</th>
                    <th scope="col" className={HEAD}>Start command</th>
                    <th scope="col" className={HEAD}>Base URL</th>
                    <th scope="col" className={HEAD}>Accounts</th>
                    <th scope="col" className={HEAD}>
                      <span className="sr-only">Actions</span>
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {applications.map((a) => (
                    <tr key={a.id} className="border-b border-border last:border-b-0">
                      <th scope="row" className={`${CELL} text-left font-semibold`}>
                        {a.name}
                      </th>
                      <td className={`${CELL} font-mono text-code break-all`}>
                        {a.startCommand}
                        {a.workingDirectory && <span className="block text-muted-foreground">in {a.workingDirectory}</span>}
                      </td>
                      <td className={`${CELL} font-mono text-code`}>{new URL(a.url).host}</td>
                      <td className={CELL}>{a.accounts.length}</td>
                      <td className={`${CELL} whitespace-nowrap text-right`}>
                        <Button variant="icon" aria-label={`Edit ${a.name}`} onClick={() => show(a)}>
                          <Pencil aria-hidden="true" className="size-4" />
                        </Button>
                        <Button variant="icon" aria-label={`Delete ${a.name}`} onClick={() => setDeleting(a)}>
                          <Trash2 aria-hidden="true" className="size-4" />
                        </Button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      </Card>

      {open && (
        <QaApplicationForm
          key={open.key}
          projectId={projectId}
          application={open.application}
          suggestion={open.suggestion}
          onSaved={(saved) => {
            setOpen((old) => old && { ...old, application: saved })
            void load()
          }}
          onClose={() => setOpen(null)}
        />
      )}

      {deleting && (
        <DeleteApplicationDialog
          application={deleting}
          onCancel={() => setDeleting(null)}
          onDeleted={() => {
            setOpen((old) => (old?.application?.id === deleting.id ? null : old))
            setDeleting(null)
            void load()
          }}
        />
      )}
    </div>
  )
}

function DeleteApplicationDialog({ application, onCancel, onDeleted }: { application: QaApplication; onCancel: () => void; onDeleted: () => void }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, busy, onCancel })

  const confirm = async () => {
    setBusy(true)
    setError(null)

    try {
      await deleteQaApplication(application.id)
      onDeleted()
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not delete the application.'))
      setBusy(false)
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-scrim p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="delete-qa-app-title"
        aria-describedby="delete-qa-app-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <h2 id="delete-qa-app-title" className="font-serif text-title font-medium leading-snug text-foreground">
          Delete {application.name}?
        </h2>
        <p id="delete-qa-app-body" className="text-ui leading-relaxed text-muted-foreground">
          This deletes its accounts, stored passwords and parameters. It cannot be undone. Your code and earlier QA runs stay.
        </p>
        <FormFeedback error={error} />
        <div className="flex justify-end gap-2 pt-1">
          <Button ref={initialFocusRef} variant="secondary" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={() => void confirm()}>
            {busy ? 'Deleting…' : 'Delete'}
          </Button>
        </div>
      </section>
    </div>
  )
}
