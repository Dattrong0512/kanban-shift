import { useEffect, useState } from 'react'
import { ChevronDown, FolderGit2, GitBranch, Plus } from 'lucide-react'
import { checkoutBranches, listStashes, type CheckoutState, type GitCheckout, type StashEntry } from './checkoutApi'
import type { BranchList } from './gitApi'
import { OptionPicker, PICKER_BUTTON_CLASS as button } from '../../shared/ui/OptionPicker'

const input = 'min-w-0 flex-1 rounded-control border border-field bg-background px-1.5 py-1 text-meta text-foreground'

/** The folder that Git Changes works in. Its branch is shown right below, so the closed control only has the folder name. */
export function CheckoutPicker({ list, checkout, onChoose }: {
  list: readonly GitCheckout[]
  checkout: GitCheckout
  onChoose: (id: string) => void
}) {
  if (list.length <= 1) {
    return (
      <p title={checkout.path} className="flex min-w-0 flex-1 items-center gap-1.5 text-meta text-foreground">
        <FolderGit2 aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="sr-only">Checkout: </span>
        <span className="min-w-0 wrap-anywhere">{checkout.name}</span>
      </p>
    )
  }

  return (
    <OptionPicker
      id="git-checkout"
      name="Checkout"
      icon={FolderGit2}
      value={checkout.id}
      onChoose={onChoose}
      options={list.map((c) => ({
        id: c.id,
        label: c.name,
        title: c.path,
        details: [c.ticketKey, c.branch ?? 'detached', c.missing ? 'folder missing' : c.busy ? 'in use' : null].filter((d) => d !== null),
      }))}
    />
  )
}

export function BranchPicker({ project, checkout, disabled, onChoose }: {
  project: string
  checkout: GitCheckout
  disabled: boolean
  onChoose: (branch: string, create: boolean, remote?: string) => void
}) {
  const [open, setOpen] = useState(false)
  const [remote, setRemote] = useState(false)
  const [creating, setCreating] = useState(false)
  const [query, setQuery] = useState('')
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [error, setError] = useState(false)

  useEffect(() => {
    if (!open) {
      return
    }
    let active = true
    void checkoutBranches(project, checkout.id).then((list) => {
      if (active) {
        setBranches(list)
      }
    }, () => {
      if (active) {
        setError(true)
      }
    })
    return () => { active = false }
  }, [open, project, checkout.id])

  const choose = (branch: string, create: boolean, from?: string) => {
    setOpen(false)
    onChoose(branch, create, from)
  }
  const rows = (remote ? branches?.remote : branches?.local)?.filter((b) => b.name.toLowerCase().includes(query.trim().toLowerCase()))
  return (
    <div className="relative" onKeyDown={(e) => {
      if (open && e.key === 'Escape') {
        e.stopPropagation()
        setOpen(false)
        e.currentTarget.querySelector('button')?.focus()
      }
    }} onBlur={(e) => {
      if (!e.currentTarget.contains(e.relatedTarget)) {
        setOpen(false)
      }
    }}>
      <button type="button" aria-label="Switch branch" aria-expanded={open}
        className={button + ' flex w-full items-center gap-1.5'}
        onClick={() => {
          setQuery('')
          setBranches(null)
          setError(false)
          setCreating(false)
          setOpen(!open)
        }}>
        <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="flex-1 truncate text-left">{checkout.branch ?? 'Detached at ' + checkout.headSha?.slice(0, 7)}</span>
        <ChevronDown aria-hidden="true" className="size-4" />
      </button>
      {open && (
        <div className="absolute inset-x-0 top-full z-20 mt-1 flex flex-col gap-2 rounded-control border border-border bg-card p-2 shadow-card-drag">
          <form className="flex gap-1" onSubmit={(e) => {
            e.preventDefault()
            if (creating && query.trim() && !disabled) {
              choose(query.trim(), true)
            }
          }}>
            <input autoFocus className={input} aria-label={creating ? 'Branch name' : 'Filter branches'}
              placeholder={creating ? 'Branch name' : 'Filter branches'} value={query} onChange={(e) => setQuery(e.target.value)} />
            <button type="button" className={button} onClick={() => setCreating(!creating)}>{creating ? 'Cancel' : 'New Branch'}</button>
          </form>
          {creating ? (
            <button type="button" className={button} disabled={disabled || !query.trim()} onClick={() => choose(query.trim(), true)}>Create and switch</button>
          ) : (
            <>
              <div className="flex gap-1">
                {['Locals', 'Remotes'].map((label, i) => (
                  <button type="button" key={label} aria-pressed={remote === (i === 1)}
                    className="cursor-pointer border-b-2 border-transparent px-2 py-1 aria-pressed:border-primary aria-pressed:text-foreground"
                    onClick={() => setRemote(i === 1)}>{label}</button>
                ))}
              </div>
              <div className="max-h-52 overflow-auto">
                {error ? 'Could not load branches.' : !rows ? 'Loading…' : rows.length === 0 ? 'No branches found.' : rows.map((b) => (
                  <button key={b.name} type="button" disabled={disabled}
                    className="flex w-full cursor-pointer items-center gap-1.5 rounded-control p-1 text-left hover:bg-muted aria-current:font-semibold"
                    aria-current={b.name === checkout.branch && !remote}
                    onClick={() => {
                      if ('shortName' in b) {
                        const local = branches?.local.find((branch) => branch.upstream === b.name)
                        choose(local?.name ?? b.shortName, false, b.hasLocal ? undefined : b.name)
                      } else {
                        choose(b.name, false)
                      }
                    }}>
                    <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
                    <span className="truncate" title={b.name}>{b.name}</span>
                  </button>
                ))}
              </div>
            </>
          )}
        </div>
      )}
    </div>
  )
}

export function Stashes({ project, state, disabled, onSave, onApply }: {
  project: string
  state: CheckoutState
  disabled: boolean
  onSave: () => void
  onApply: (sha: string) => void
}) {
  const [entries, setEntries] = useState<StashEntry[] | null>(null)
  const [error, setError] = useState(false)
  useEffect(() => {
    let active = true
    void listStashes(project, state.checkout.id).then((list) => {
      if (active) {
        setEntries(list)
        setError(false)
      }
    }, () => {
      if (active) {
        setError(true)
      }
    })
    return () => { active = false }
  }, [project, state])

  return (
    <details className="border-t border-border px-3 py-2 text-meta">
      <summary className="cursor-pointer font-medium">Stashes ({error ? '?' : entries?.length ?? '…'})</summary>
      {error && <p role="alert">Could not load stashes.</p>}
      <button type="button" className={button + ' my-2 flex items-center gap-1'} disabled={disabled || state.status.isClean} onClick={onSave}>
        <Plus aria-hidden="true" className="size-3.5" /> Stash all including untracked
      </button>
      {entries?.map((entry) => (
        <div key={entry.sha} className="flex items-center gap-2 py-1">
          <span className="flex-1 truncate" title={entry.subject}>{entry.subject}</span>
          <button type="button" disabled={disabled || !state.status.isClean} className={button}
            title={state.status.isClean ? 'Apply and keep this stash' : 'A clean checkout is required'} onClick={() => onApply(entry.sha)}>Apply</button>
        </div>
      ))}
    </details>
  )
}
