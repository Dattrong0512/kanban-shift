import { useState } from 'react'
import { PlugZap, Plus, Trash2 } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button, Card, CardHeader, CardTitle, Field, FIELD_INPUT_CLASS } from '../../shared/ui'
import { FormFeedback } from '../../shared/ui/FormFeedback'
import { saveQaApplication, testQaApplication, type QaApplication, type QaConnection, type QaSuggestion } from './browserQaApi'
import { secretStore } from '../../lib/platform'

interface AccountRow {
  row: number
  id: string | null
  name: string
  username: string
  /** Typed now. Empty with a stored password keeps that password. */
  password: string
  hasPassword: boolean
  role: string
}

interface ParameterRow {
  row: number
  id: string | null
  key: string
  value: string
  secret: boolean
  /** The host has a value for this secret. */
  stored: boolean
}

interface Props {
  projectId: string
  /** Null for a new application. */
  application: QaApplication | null
  /** Fills a new application. */
  suggestion?: QaSuggestion | null
  onSaved: (application: QaApplication) => void
  onClose: () => void
}

const STORED = '••••••••'
const HEAD = 'px-1 py-1.5 text-left font-semibold'
const CELL = 'px-1 py-1 align-top'

let nextRow = 0

const accountRows = (application: QaApplication | null): AccountRow[] =>
  (application?.accounts ?? []).map((a) => ({ ...a, row: ++nextRow, password: '' }))

const parameterRows = (application: QaApplication | null): ParameterRow[] =>
  (application?.parameters ?? []).map((p) => ({ row: ++nextRow, id: p.id, key: p.key, value: p.value ?? '', secret: p.secret, stored: p.secret }))

/** One application: how to start it, who can sign in, and the variables it gets. */
export function QaApplicationForm({ projectId, application, suggestion = null, onSaved, onClose }: Props) {
  const start = application ?? suggestion
  const [name, setName] = useState(start?.name ?? '')
  const [directory, setDirectory] = useState(start?.workingDirectory ?? '')
  const [command, setCommand] = useState(start?.startCommand ?? '')
  const [url, setUrl] = useState(start?.url ?? '')
  const [loginPath, setLoginPath] = useState(start?.loginPath ?? '')
  const [minutes, setMinutes] = useState(String(application?.timeLimitMinutes ?? 20))
  const [accounts, setAccounts] = useState(() => accountRows(application))
  const [parameters, setParameters] = useState(() => parameterRows(application))
  const [approved, setApproved] = useState(false)
  const [dirty, setDirty] = useState(!application)
  const [busy, setBusy] = useState<'save' | 'test' | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [connection, setConnection] = useState<QaConnection | null>(null)

  const limit = Number(minutes)
  const minutesError = Number.isInteger(limit) && limit >= 2 && limit <= 60 ? null : 'Enter a number from 2 to 60.'
  const needsApproval = !application || application.startCommand !== command.trim() || application.workingDirectory !== directory.trim()

  const touch = () => {
    setDirty(true)
    setStatus(null)
    setConnection(null)
  }

  const changeAccount = (row: number, change: Partial<AccountRow>) => {
    setAccounts((old) => old.map((a) => (a.row === row ? { ...a, ...change } : a)))
    touch()
  }

  const changeParameter = (row: number, change: Partial<ParameterRow>) => {
    setParameters((old) => old.map((p) => (p.row === row ? { ...p, ...change } : p)))
    touch()
  }

  const save = async () => {
    setBusy('save')
    setError(null)
    setStatus(null)

    try {
      const saved = await saveQaApplication(projectId, application?.id ?? null, {
        name,
        workingDirectory: directory,
        startCommand: command,
        url,
        loginPath,
        timeLimitMinutes: limit,
        approved,
        accounts: accounts.map((a) => ({
          id: a.id,
          name: a.name,
          username: a.username,
          password: a.password === '' && a.hasPassword ? null : a.password,
          role: a.role,
        })),
        parameters: parameters.map((p) => ({ id: p.id, key: p.key, value: p.secret && p.stored && p.value === '' ? null : p.value, secret: p.secret })),
      })
      setDirectory(saved.workingDirectory)
      setCommand(saved.startCommand)
      setUrl(saved.url)
      setAccounts(accountRows(saved))
      setParameters(parameterRows(saved))
      setApproved(false)
      setDirty(false)
      setStatus('Saved.')
      onSaved(saved)
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save the application.'))
    } finally {
      setBusy(null)
    }
  }

  const test = async () => {
    if (!application) {
      return
    }

    setBusy('test')
    setError(null)
    setStatus(null)
    setConnection(null)

    try {
      setConnection(await testQaApplication(application.id))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not test the connection.'))
    } finally {
      setBusy(null)
    }
  }

  const text = (value: string, set: (value: string) => void, mono = false) => ({
    value,
    onChange: (e: { target: { value: string } }) => {
      set(e.target.value)
      touch()
    },
    className: `${FIELD_INPUT_CLASS} ${mono ? 'font-mono' : ''}`,
  })

  return (
    <Card as="section" aria-label={application ? application.name : 'New application'} padding="none">
      <CardHeader>
        <CardTitle serif>{application ? application.name : 'New application'}</CardTitle>
        <Button variant="ghost" disabled={busy !== null} onClick={onClose}>
          Close
        </Button>
      </CardHeader>
      <form
        aria-label="Application"
        className="@container flex flex-col gap-6 p-4"
        onSubmit={(e) => {
          e.preventDefault()
          void save()
        }}
      >
        <div className="grid gap-3 @[560px]:grid-cols-2">
          <Field label="Name">
            <input {...text(name, setName)} placeholder="Customer Portal" />
          </Field>
          <Field label="Working directory" hint="A folder of the repository. Empty for its root.">
            <input {...text(directory, setDirectory, true)} placeholder="customer" />
          </Field>
          <Field label="Start command" hint="Must keep running. It runs in the ticket's workspace." className="@[560px]:col-span-2">
            <input
              {...text(
                command,
                (value) => {
                  setCommand(value)
                  setApproved(false)
                },
                true,
              )}
              placeholder="npm run dev"
            />
          </Field>
          <Field label="Base URL" hint="On this computer only.">
            <input {...text(url, setUrl, true)} placeholder="http://localhost:5173" />
          </Field>
          <Field label="Login URL" hint="A path of the app. Empty when there is no sign-in.">
            <input {...text(loginPath, setLoginPath, true)} placeholder="/login" />
          </Field>
          <Field label="Timeout (minutes)" error={minutesError}>
            <input type="number" min="2" max="60" {...text(minutes, setMinutes)} />
          </Field>
        </div>

        <section aria-label="Authentication" className="flex flex-col gap-2">
          <h3 className="text-ui font-semibold text-foreground">Authentication</h3>
          <p className="text-meta text-muted-foreground">
            Use test accounts only. Passwords stay in {secretStore}. The AI never sees them: KanbanShift types them into the page.
          </p>
          {accounts.length > 0 && (
            <div className="overflow-x-auto">
              <table className="w-full min-w-[560px] border-collapse text-ui text-foreground">
                <thead className="text-meta text-muted-foreground">
                  <tr>
                    <th scope="col" className={HEAD}>Account</th>
                    <th scope="col" className={HEAD}>Username</th>
                    <th scope="col" className={HEAD}>Password</th>
                    <th scope="col" className={HEAD}>Role</th>
                    <th scope="col" className={HEAD}>
                      <span className="sr-only">Delete</span>
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {accounts.map((a, index) => {
                    const label = a.name || `account ${index + 1}`

                    return (
                      <tr key={a.row}>
                        <td className={CELL}>
                          <input
                            aria-label={`Name of account ${index + 1}`}
                            value={a.name}
                            placeholder="Default User"
                            onChange={(e) => changeAccount(a.row, { name: e.target.value })}
                            className={FIELD_INPUT_CLASS}
                          />
                        </td>
                        <td className={CELL}>
                          <input
                            aria-label={`Username of ${label}`}
                            value={a.username}
                            autoComplete="off"
                            placeholder="user@test.com"
                            onChange={(e) => changeAccount(a.row, { username: e.target.value })}
                            className={FIELD_INPUT_CLASS}
                          />
                        </td>
                        <td className={CELL}>
                          <input
                            type="password"
                            aria-label={`Password of ${label}`}
                            value={a.password}
                            autoComplete="new-password"
                            placeholder={a.hasPassword ? STORED : ''}
                            onChange={(e) => changeAccount(a.row, { password: e.target.value })}
                            className={FIELD_INPUT_CLASS}
                          />
                        </td>
                        <td className={CELL}>
                          <input
                            aria-label={`Role of ${label}`}
                            value={a.role}
                            placeholder="Customer"
                            onChange={(e) => changeAccount(a.row, { role: e.target.value })}
                            className={FIELD_INPUT_CLASS}
                          />
                        </td>
                        <td className={CELL}>
                          <Button
                            variant="icon"
                            aria-label={`Delete ${label}`}
                            onClick={() => {
                              setAccounts((old) => old.filter((x) => x.row !== a.row))
                              touch()
                            }}
                          >
                            <Trash2 aria-hidden="true" className="size-4" />
                          </Button>
                        </td>
                      </tr>
                    )
                  })}
                </tbody>
              </table>
            </div>
          )}
          <Button
            variant="ghost"
            className="self-start"
            onClick={() => {
              setAccounts((old) => [...old, { row: ++nextRow, id: null, name: '', username: '', password: '', hasPassword: false, role: '' }])
              touch()
            }}
          >
            <Plus aria-hidden="true" className="size-4" />
            Add account
          </Button>
        </section>

        <section aria-label="Custom parameters" className="flex flex-col gap-2">
          <h3 className="text-ui font-semibold text-foreground">Custom parameters</h3>
          <p className="text-meta text-muted-foreground">
            Environment variables of the start command. The browser may also load an address of this computer that is given here, such as API_URL.
          </p>
          {parameters.length > 0 && (
            <div className="overflow-x-auto">
              <table className="w-full min-w-[480px] border-collapse text-ui text-foreground">
                <thead className="text-meta text-muted-foreground">
                  <tr>
                    <th scope="col" className={HEAD}>Key</th>
                    <th scope="col" className={HEAD}>Value</th>
                    <th scope="col" className={HEAD}>Secret</th>
                    <th scope="col" className={HEAD}>
                      <span className="sr-only">Delete</span>
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {parameters.map((p, index) => {
                    const label = p.key || `parameter ${index + 1}`

                    return (
                      <tr key={p.row}>
                        <td className={CELL}>
                          <input
                            aria-label={`Key of parameter ${index + 1}`}
                            value={p.key}
                            placeholder="API_URL"
                            onChange={(e) => changeParameter(p.row, { key: e.target.value })}
                            className={`${FIELD_INPUT_CLASS} font-mono`}
                          />
                        </td>
                        <td className={CELL}>
                          <input
                            type={p.secret ? 'password' : 'text'}
                            aria-label={`Value of ${label}`}
                            value={p.value}
                            autoComplete={p.secret ? 'new-password' : 'off'}
                            placeholder={p.secret && p.stored ? STORED : ''}
                            onChange={(e) => changeParameter(p.row, { value: e.target.value })}
                            className={`${FIELD_INPUT_CLASS} font-mono`}
                          />
                        </td>
                        <td className={`${CELL} pt-3.5 text-center`}>
                          <input
                            type="checkbox"
                            aria-label={`${label} is a secret`}
                            checked={p.secret}
                            onChange={(e) => changeParameter(p.row, { secret: e.target.checked })}
                            className="size-4 cursor-pointer accent-primary"
                          />
                        </td>
                        <td className={CELL}>
                          <Button
                            variant="icon"
                            aria-label={`Delete ${label}`}
                            onClick={() => {
                              setParameters((old) => old.filter((x) => x.row !== p.row))
                              touch()
                            }}
                          >
                            <Trash2 aria-hidden="true" className="size-4" />
                          </Button>
                        </td>
                      </tr>
                    )
                  })}
                </tbody>
              </table>
            </div>
          )}
          <Button
            variant="ghost"
            className="self-start"
            onClick={() => {
              setParameters((old) => [...old, { row: ++nextRow, id: null, key: '', value: '', secret: false, stored: false }])
              touch()
            }}
          >
            <Plus aria-hidden="true" className="size-4" />
            Add parameter
          </Button>
        </section>

        <div className="flex flex-col gap-3 border-t border-border pt-4">
          {needsApproval && (
            <label className="inline-flex cursor-pointer items-start gap-2 text-ui text-foreground">
              <input type="checkbox" checked={approved} onChange={(e) => setApproved(e.target.checked)} className="mt-0.5 size-4 shrink-0 accent-primary" />
              KanbanShift may run this start command on my computer for every QA run of this project.
            </label>
          )}
          <div className="flex flex-wrap items-center gap-2">
            <Button variant="secondary" disabled={busy !== null || dirty} onClick={() => void test()}>
              <PlugZap aria-hidden="true" className="size-4" />
              {busy === 'test' ? 'Starting the app…' : 'Test connection'}
            </Button>
            <Button type="submit" variant="primary" disabled={busy !== null || !dirty || (needsApproval && !approved) || minutesError !== null}>
              {busy === 'save' ? 'Saving…' : 'Save'}
            </Button>
            {dirty && <span className="text-meta text-muted-foreground">Save first, then test the connection.</span>}
          </div>
          <FormFeedback error={error ?? (connection && !connection.ok ? connection.message : null)} status={connection?.ok ? connection.message : status} />
          {connection?.output && (
            <pre className="max-h-48 overflow-auto rounded-card bg-muted p-3 font-mono text-code whitespace-pre-wrap text-foreground">{connection.output}</pre>
          )}
        </div>
      </form>
    </Card>
  )
}
