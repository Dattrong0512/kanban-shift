import type { QaApplication } from './browserQaApi'
import { defaultTicks, tickOf, ticksOf, type QaTicks } from './qaSelection'

interface Props {
  applications: QaApplication[]
  ticks: QaTicks
  disabled: boolean
  onChange: (ticks: QaTicks) => void
}

const CHECKBOX = 'size-4 shrink-0 cursor-pointer accent-primary disabled:cursor-not-allowed'
const LABEL = 'inline-flex min-h-7 cursor-pointer items-center gap-2 text-ui text-foreground'

/** Which applications to test, and as whom. */
export function QaTargetPicker({ applications, ticks, disabled, onChange }: Props) {
  const set = (keys: string[], on: boolean) => {
    const next = new Set(ticks)
    keys.forEach((key) => (on ? next.add(key) : next.delete(key)))
    onChange(next)
  }

  return (
    <fieldset disabled={disabled} className="flex flex-col gap-2">
      <legend className="mb-1 text-ui font-semibold text-muted-foreground">Applications and accounts</legend>
      {applications.map((app) => {
        const all = ticksOf(app)
        const count = all.filter((key) => ticks.has(key)).length

        return (
          <div key={app.id} role="group" aria-label={app.name} className="flex flex-col">
            <label className={`${LABEL} font-semibold`}>
              <input
                type="checkbox"
                className={CHECKBOX}
                checked={count > 0}
                ref={(box) => {
                  if (box) {
                    box.indeterminate = count > 0 && !defaultTicks(app).every((key) => ticks.has(key))
                  }
                }}
                onChange={(e) => set(e.target.checked ? defaultTicks(app) : all, e.target.checked)}
              />
              {app.name}
            </label>
            <div className="flex flex-col pl-6">
              {app.accounts.map((account) => (
                <label key={account.id} className={LABEL}>
                  <input
                    type="checkbox"
                    className={CHECKBOX}
                    checked={ticks.has(tickOf(app.id, account.id))}
                    onChange={(e) => set([tickOf(app.id, account.id)], e.target.checked)}
                  />
                  {account.name}
                  {account.role && account.role !== account.name && <span className="text-muted-foreground">{account.role}</span>}
                </label>
              ))}
              <label className={LABEL}>
                <input
                  type="checkbox"
                  className={CHECKBOX}
                  checked={ticks.has(tickOf(app.id, null))}
                  onChange={(e) => set([tickOf(app.id, null)], e.target.checked)}
                />
                Guest
                <span className="text-muted-foreground">not signed in</span>
              </label>
            </div>
          </div>
        )
      })}
    </fieldset>
  )
}
