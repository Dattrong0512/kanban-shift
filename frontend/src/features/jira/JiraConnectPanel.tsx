import { useEffect, useRef, useState, type FormEvent } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  ExternalLink,
  KeyRound,
  Link2,
  Loader2,
  LogIn,
  RefreshCw,
  Unplug,
  XCircle,
} from 'lucide-react'
import { Button, Card, CardHeader, CardTitle, Chip, FIELD_INPUT_CLASS, Field } from '../../components'
import { apiErrorMessage } from '../../lib/api'
import {
  cancelJiraConnect,
  connectJiraApiToken,
  disconnectJira,
  selectJiraSite,
  startJiraOAuth,
  testJiraConnection,
  type JiraConnection,
} from '../../lib/jira'
import type { Realtime } from '../../lib/realtime'
import { useTabReturnRefresh } from '../../lib/useTabReturnRefresh'
import { JiraPermissions } from './JiraPermissions'
import { useJiraConnection } from './useJiraConnection'

export interface JiraConnectPanelProps {
  realtime?: Realtime | null
  onConnected?: (connection: JiraConnection) => void
  onConnectionChange?: (connection: JiraConnection | null) => void
  compact?: boolean
  refreshToken?: number
}

/**
 * Reusable Atlassian Remote MCP connection panel (OAuth 2.1, API token, reconnect, site picker, realtime updates).
 * Works standalone without a project (Onboarding with `compact={true}`) and inside Settings -> Jira (`compact={false}`).
 */
export function JiraConnectPanel({
  realtime = null,
  onConnected,
  onConnectionChange,
  compact = false,
  refreshToken = 0,
}: JiraConnectPanelProps) {
  const { connection, setConnection, error, reload } = useJiraConnection(realtime)
  const [busy, setBusy] = useState<string | null>(null)
  const [failure, setFailure] = useState<string | null>(null)
  const [tokenForm, setTokenForm] = useState(false)
  const [email, setEmail] = useState('')
  const [token, setToken] = useState('')
  const [site, setSite] = useState('')
  const onConnectedRef = useRef(onConnected)
  const onConnectionChangeRef = useRef(onConnectionChange)
  const prevStatusRef = useRef<JiraConnection['status'] | null>(null)
  const lastRefreshTokenRef = useRef(refreshToken)

  useTabReturnRefresh(reload, true)

  useEffect(() => {
    onConnectedRef.current = onConnected
    onConnectionChangeRef.current = onConnectionChange
  }, [onConnected, onConnectionChange])

  useEffect(() => {
    if (refreshToken === lastRefreshTokenRef.current) {
      return
    }

    lastRefreshTokenRef.current = refreshToken

    if (refreshToken > 0) {
      reload()
    }
  }, [refreshToken, reload])

  useEffect(() => {
    const nextStatus = connection?.status ?? null
    const prevStatus = prevStatusRef.current

    if (connection !== null || prevStatus !== null) {
      onConnectionChangeRef.current?.(connection)
    }

    if (connection && nextStatus === 'connected' && prevStatus !== null && prevStatus !== 'connected') {
      onConnectedRef.current?.(connection)
    }

    if (nextStatus !== null) {
      prevStatusRef.current = nextStatus
    }
  }, [connection])

  const run = async (name: string, action: () => Promise<JiraConnection | void>) => {
    setBusy(name)
    setFailure(null)

    try {
      const next = await action()

      if (next) {
        setConnection(next)
      } else {
        reload()
      }
    } catch (e) {
      setFailure(apiErrorMessage(e, 'The Jira request failed.'))
    } finally {
      setBusy(null)
    }
  }

  const toggleTokenForm = () => {
    if (!tokenForm && connection) {
      if (!email && connection.accountEmail) {
        setEmail(connection.accountEmail)
      }

      if (!site && connection.siteUrl) {
        setSite(connection.siteUrl)
      }
    }

    setTokenForm(!tokenForm)
  }

  const submitToken = (e: FormEvent) => {
    e.preventDefault()
    void run('token', async () => {
      const next = await connectJiraApiToken(email, token, site.trim() || null)
      setToken('')
      setTokenForm(false)
      return next
    })
  }

  const needsReconnect = connection?.status === 'reconnectRequired'
  const showConnectOptions = connection !== null && (connection.status === 'disconnected' || connection.status === 'error' || needsReconnect)
  const preferApiToken = needsReconnect && connection?.authKind === 'apiToken'
  const authLabel = connection?.authKind === 'apiToken' ? 'API token' : 'Atlassian sign-in'

  const statusChip =
    connection?.status === 'connected' ? (
      <Chip tone="success" icon={CheckCircle2}>
        Connected
      </Chip>
    ) : needsReconnect ? (
      <Chip tone="warning" icon={AlertTriangle}>
        Reconnect required
      </Chip>
    ) : null

  const body = (
    <>
      {!connection && !error && (
        <p className="flex items-center gap-2 text-[14px] text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Checking the connection…</span>
        </p>
      )}

      {error && (
        <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>{error}</span>
        </p>
      )}

      {failure && (
        <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>{failure}</span>
        </p>
      )}

      {connection?.status === 'connecting' && (
        <div className="flex flex-col gap-3">
          <p role="status" className="flex items-center gap-2 text-[14px] text-foreground">
            <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none" />
            <span>Waiting for you to sign in to Atlassian in the browser…</span>
          </p>
          <div className="flex flex-wrap gap-2">
            {connection.authorizeUrl && (
              <a
                href={connection.authorizeUrl}
                target="_blank"
                rel="noreferrer noopener"
                className="inline-flex h-9 items-center gap-2 rounded-pill border border-border bg-card px-4 text-[14px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted"
              >
                <ExternalLink aria-hidden="true" className="size-4" />
                Open sign-in page
              </a>
            )}
            <Button variant="secondary" disabled={busy !== null} onClick={() => void run('cancel', cancelJiraConnect)}>
              Cancel
            </Button>
          </div>
        </div>
      )}

      {showConnectOptions && connection && (
        <div className="flex flex-col gap-3">
          {needsReconnect && (
            <div role="alert" className="flex flex-col gap-1 rounded-card border border-warning/40 bg-warning/10 px-3.5 py-2.5 text-[13px]">
              <p className="flex flex-wrap items-center gap-1.5 font-semibold text-warning">
                <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
                <span>Reconnect required</span>
                <span className="font-normal text-muted-foreground">
                  {connection.accountEmail ? `as ${connection.accountEmail}` : ''} · {authLabel}
                </span>
              </p>
              {connection.error && <p className="text-foreground">{connection.error}</p>}
            </div>
          )}

          {connection.status === 'error' && connection.error && (
            <p role="alert" className="flex items-center gap-1.5 text-[13px] text-warning">
              <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
              <span>{connection.error}</span>
            </p>
          )}

          <p className="text-[13px] text-muted-foreground">Tokens stay in Windows Credential Manager; passwords never reach KanbanShift.</p>

          <div className="flex flex-wrap gap-2">
            {preferApiToken ? (
              <>
                <Button variant="primary" aria-expanded={tokenForm} disabled={busy !== null} onClick={toggleTokenForm}>
                  <KeyRound aria-hidden="true" className="size-4" />
                  Reconnect with API token
                </Button>
                <Button variant="secondary" disabled={busy !== null} onClick={() => void run('oauth', startJiraOAuth)}>
                  {busy === 'oauth' ? (
                    <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  ) : (
                    <LogIn aria-hidden="true" className="size-4" />
                  )}
                  Connect with Atlassian
                </Button>
              </>
            ) : (
              <>
                <Button variant="primary" disabled={busy !== null} onClick={() => void run('oauth', startJiraOAuth)}>
                  {busy === 'oauth' ? (
                    <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  ) : (
                    <LogIn aria-hidden="true" className="size-4" />
                  )}
                  {needsReconnect ? 'Reconnect with Atlassian' : 'Connect with Atlassian'}
                </Button>
                <Button variant="secondary" aria-expanded={tokenForm} onClick={toggleTokenForm}>
                  <KeyRound aria-hidden="true" className="size-4" />
                  Use an API token
                </Button>
              </>
            )}
            {needsReconnect && (
              <Button variant="secondary" disabled={busy !== null} onClick={() => void run('test', testJiraConnection)}>
                {busy === 'test' ? (
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                ) : (
                  <RefreshCw aria-hidden="true" className="size-4" />
                )}
                Test connection
              </Button>
            )}
            {(connection.status === 'error' || needsReconnect) && (
              <Button variant="secondary" disabled={busy !== null} onClick={() => void run('disconnect', disconnectJira)}>
                <Unplug aria-hidden="true" className="size-4" />
                Forget connection
              </Button>
            )}
          </div>

          {tokenForm && (
            <form onSubmit={submitToken} className="grid min-w-0 gap-3 sm:grid-cols-2" aria-label="API token sign-in">
              <Field label="Atlassian email" required className="min-w-0">
                <input className={FIELD_INPUT_CLASS} type="email" required autoComplete="username" value={email} onChange={(e) => setEmail(e.target.value)} />
              </Field>
              <Field label="API token" required className="min-w-0">
                <input className={FIELD_INPUT_CLASS} type="password" required autoComplete="off" value={token} onChange={(e) => setToken(e.target.value)} />
              </Field>
              <Field label="Site (optional)" className="min-w-0 sm:col-span-2">
                <input className={FIELD_INPUT_CLASS} placeholder="your-team.atlassian.net" value={site} onChange={(e) => setSite(e.target.value)} />
              </Field>
              <div>
                <Button type="submit" variant="primary" disabled={busy !== null}>
                  {busy === 'token' ? (
                    <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  ) : (
                    <Link2 aria-hidden="true" className="size-4" />
                  )}
                  Connect
                </Button>
              </div>
            </form>
          )}
        </div>
      )}

      {connection?.status === 'connected' && (
        <div className="flex flex-col gap-3">
          <p role="status" className="flex flex-wrap items-center gap-1.5 text-[14px] text-foreground">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
            <span>Connected</span>
            <span className="text-muted-foreground">
              {connection.accountEmail ? `as ${connection.accountEmail}` : ''} · {authLabel}
            </span>
          </p>
          <Field label="Site" className={compact ? 'min-w-0 w-full' : 'max-w-[420px]'}>
            <select className={FIELD_INPUT_CLASS} value={connection.cloudId ?? ''} onChange={(e) => void run('site', () => selectJiraSite(e.target.value))}>
              {!connection.cloudId && <option value="">Choose a site…</option>}
              {connection.sites.map((s) => (
                <option key={s.cloudId} value={s.cloudId}>
                  {s.name} — {s.url}
                </option>
              ))}
            </select>
          </Field>
          {!connection.cloudId && (
            <p className="flex items-center gap-1.5 text-[13px] text-warning">
              <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
              <span>Choose which Atlassian site this install reads from.</span>
            </p>
          )}
          <div className="flex flex-wrap gap-2">
            <Button variant="secondary" disabled={busy !== null} onClick={() => void run('test', testJiraConnection)}>
              {busy === 'test' ? (
                <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              ) : (
                <RefreshCw aria-hidden="true" className="size-4" />
              )}
              Test connection
            </Button>
            <Button variant="secondary" disabled={busy !== null} onClick={() => void run('disconnect', disconnectJira)}>
              <Unplug aria-hidden="true" className="size-4" />
              Disconnect
            </Button>
          </div>
        </div>
      )}
    </>
  )

  if (compact) {
    return (
      <section aria-label="Atlassian connection" className="flex min-w-0 flex-col gap-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <p className="text-[13px] text-muted-foreground">Read Jira issues through the official Atlassian Remote MCP server with read-only scopes.</p>
          {statusChip}
        </div>
        <JiraPermissions />
        {body}
      </section>
    )
  }

  return (
    <Card as="section" aria-label="Atlassian connection" padding="none">
      <CardHeader>
        <div className="flex flex-col gap-0.5">
          <CardTitle serif>Atlassian connection</CardTitle>
          <p className="text-[13px] text-muted-foreground">Read Jira issues through the official Atlassian Remote MCP server with read-only scopes.</p>
        </div>
        {statusChip}
      </CardHeader>

      <div className="flex flex-col gap-3 p-4">
        <JiraPermissions />
        {body}
      </div>
    </Card>
  )
}
