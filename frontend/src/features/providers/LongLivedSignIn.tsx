import { useState, type FormEvent } from 'react'
import { Clock, SquareTerminal, Trash2 } from 'lucide-react'
import { secretStore } from '../../lib/platform'
import { Button } from '../../shared/ui/Button'
import { FIELD_INPUT_CLASS } from '../../shared/ui/Field'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { openLongLivedLogin, removeLongLivedLogin, saveLongLivedLogin, type ProviderStatus } from './providerApi'

interface Props {
  provider: ProviderStatus
  busy: boolean
  run: (name: string, action: () => Promise<unknown>) => Promise<void>
  onChange: (status: ProviderStatus) => void
}

/** D5: a Claude Code sign-in that lasts a year, made with `claude setup-token`. */
export function LongLivedSignIn({ provider, busy, run, onChange }: Props) {
  const [open, setOpen] = useState(false)
  const [token, setToken] = useState('')
  const active = provider.auth.method === 'longLived'

  const save = (e: FormEvent) => {
    e.preventDefault()
    void run('longLived', async () => {
      onChange(await saveLongLivedLogin(token))
      setToken('')
      setOpen(false)
    })
  }

  const close = () => {
    setToken('')
    setOpen(false)
  }

  return (
    <div className="flex flex-col gap-2">
      <h3 className="text-ui font-semibold">Long-lived sign-in</h3>
      <p className="text-meta text-muted-foreground">
        <InlineCodeText
          text={
            active
              ? 'Every session uses this sign-in. It needs no refresh, so Claude Code stays signed in while a ticket runs.'
              : 'Signed out too often? A token from `claude setup-token` lasts one year. It needs a Claude subscription.'
          }
        />
      </p>
      {!open ? (
        <div className="flex flex-wrap items-center gap-2">
          <Button variant="secondary" disabled={busy} onClick={() => setOpen(true)}>
            <Clock aria-hidden="true" className="size-4" /> {active ? 'Replace token' : 'Set up'}
          </Button>
          {active && (
            <Button variant="secondary" disabled={busy} onClick={() => void run('longLived', async () => onChange(await removeLongLivedLogin()))}>
              <Trash2 aria-hidden="true" className="size-4" /> Remove
            </Button>
          )}
        </div>
      ) : (
        <form onSubmit={save} aria-label="Long-lived sign-in" className="flex flex-col gap-2">
          <ol className="flex list-decimal flex-col gap-2 pl-5 text-ui">
            <li>
              <span className="flex flex-wrap items-center gap-2">
                Create the token in a console and approve it in the browser.
                <Button variant="secondary" disabled={busy} onClick={() => void run('setupToken', openLongLivedLogin)}>
                  <SquareTerminal aria-hidden="true" className="size-4" /> Open console
                </Button>
              </span>
            </li>
            <li>
              <label className="flex flex-col gap-1">
                Paste the token here. It is stored in {secretStore} and not shown again.
                <input className={FIELD_INPUT_CLASS} type="password" autoComplete="off" required value={token} onChange={(e) => setToken(e.target.value)} />
              </label>
            </li>
          </ol>
          <div className="flex gap-2">
            <Button type="submit" variant="primary" disabled={busy || token.trim().length === 0}>
              Save
            </Button>
            <Button variant="secondary" onClick={close}>
              Cancel
            </Button>
          </div>
        </form>
      )}
    </div>
  )
}
