import { useEffect, useRef, useState } from 'react'
import { FileCode, Search } from 'lucide-react'
import { findFiles } from '../editor/filesApi'
import { listCheckouts } from '../git/checkoutApi'

export interface ProjectFileMentionMenuProps {
  projectId: string
  onSelect: (path: string) => void
  onClose: () => void
}

/** Searches real files in the project's primary checkout so users can insert `@path` references at the cursor. */
export function ProjectFileMentionMenu({ projectId, onSelect, onClose }: ProjectFileMentionMenuProps) {
  const [query, setQuery] = useState('')
  const [checkoutState, setCheckoutState] = useState<{
    projectId: string
    checkoutId: string | null
    error: string | null
  }>({ projectId: '', checkoutId: null, error: null })
  const [searchState, setSearchState] = useState<{
    key: string
    paths: string[]
    error: string | null
  }>({ key: '', paths: [], error: null })
  const containerRef = useRef<HTMLDivElement>(null)
  const searchRef = useRef<HTMLInputElement>(null)

  const checkoutReady = checkoutState.projectId === projectId
  const checkoutId = checkoutReady ? checkoutState.checkoutId : null
  const searchKey = checkoutId ? `${projectId}:${checkoutId}:${query.trim()}` : ''
  const loading = !checkoutReady || (Boolean(checkoutId) && searchState.key !== searchKey)
  const error = checkoutReady ? (checkoutState.error ?? (searchState.key === searchKey ? searchState.error : null)) : null
  const paths = checkoutId && searchState.key === searchKey ? searchState.paths : []

  useEffect(() => {
    searchRef.current?.focus()
    const controller = new AbortController()

    listCheckouts(projectId, controller.signal)
      .then((checkouts) => {
        if (controller.signal.aborted) {
          return
        }

        const primary = checkouts.find((item) => item.primary && !item.missing) ?? checkouts.find((item) => !item.missing)
        if (!primary) {
          setCheckoutState({ projectId, checkoutId: null, error: 'No repository checkout available.' })
          return
        }

        setCheckoutState({ projectId, checkoutId: primary.id, error: null })
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setCheckoutState({ projectId, checkoutId: null, error: 'Could not load repository files.' })
        }
      })

    return () => {
      controller.abort()
    }
  }, [projectId])

  useEffect(() => {
    if (!checkoutId) {
      return undefined
    }

    const controller = new AbortController()
    const trimmed = query.trim()
    const key = `${projectId}:${checkoutId}:${trimmed}`

    findFiles(projectId, checkoutId, trimmed, 20, controller.signal)
      .then((result) => {
        if (!controller.signal.aborted) {
          setSearchState({ key, paths: Array.isArray(result.paths) ? result.paths : [], error: null })
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setSearchState({ key, paths: [], error: 'Could not search files.' })
        }
      })

    return () => {
      controller.abort()
    }
  }, [projectId, checkoutId, query])

  useEffect(() => {
    const handleMouseDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        onClose()
      }
    }

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        onClose()
      }
    }

    document.addEventListener('mousedown', handleMouseDown)
    document.addEventListener('keydown', handleKeyDown)
    return () => {
      document.removeEventListener('mousedown', handleMouseDown)
      document.removeEventListener('keydown', handleKeyDown)
    }
  }, [onClose])

  return (
    <div
      ref={containerRef}
      role="dialog"
      aria-label="Insert file reference"
      className="project-chat-popover flex w-[320px] max-w-[calc(100vw-24px)] flex-col gap-1.5 p-2"
    >
      <div className="relative flex items-center">
        <Search aria-hidden="true" className="pointer-events-none absolute left-2.5 size-3.5 text-muted-foreground" />
        <input
          ref={searchRef}
          type="search"
          role="searchbox"
          aria-label="Search files"
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          placeholder="Search files"
          className="h-8 w-full rounded-control border border-field bg-surface pl-8 pr-2.5 text-meta text-foreground placeholder:text-muted-foreground"
        />
      </div>

      <div role="listbox" aria-label="Matching files" className="flex max-h-[200px] flex-col gap-0.5 overflow-y-auto">
        {loading ? (
          <p className="px-2.5 py-2 text-meta text-muted-foreground">Searching files…</p>
        ) : error ? (
          <p role="alert" className="px-2.5 py-2 text-meta text-danger">{error}</p>
        ) : paths.length === 0 ? (
          <p className="px-2.5 py-2 text-meta text-muted-foreground">No matching files.</p>
        ) : (
          paths.map((filePath) => (
            <button
              key={filePath}
              type="button"
              role="option"
              aria-selected={false}
              onClick={() => onSelect(filePath)}
              className="flex w-full cursor-pointer items-center gap-2 rounded-md px-2.5 py-1.5 text-left font-mono text-code text-foreground transition-colors duration-150 hover:bg-shell-hover"
            >
              <FileCode aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
              <span className="truncate">{filePath}</span>
            </button>
          ))
        )}
      </div>
    </div>
  )
}
