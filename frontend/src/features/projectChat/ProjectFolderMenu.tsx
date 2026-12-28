import { useEffect, useMemo, useRef, useState } from 'react'
import { Check, Folder, FolderPlus, Search } from 'lucide-react'
import type { Project } from '../../lib/types'
import type { ProjectEnvironmentOption } from './projectChatApi'
import { disambiguateProjectLabel, filterProjectsByQuery } from './projectChatState'

export interface ProjectFolderMenuProps {
  project: Project
  projects: readonly Project[]
  environments?: readonly ProjectEnvironmentOption[]
  selectedEnvironmentId?: string | null
  onSelectProject: (project: Project) => void
  onAddProject: () => void
  onSelectEnvironment?: (environmentId: string) => void
}

/**
 * Folder selector placed BELOW the composer input.
 * Disambiguates duplicate folder names using `repoPath`, supports path search,
 * opening a repository, and shows environment selection only when real options are supplied.
 */
export function ProjectFolderMenu({
  project,
  projects,
  environments,
  selectedEnvironmentId = null,
  onSelectProject,
  onAddProject,
  onSelectEnvironment,
}: ProjectFolderMenuProps) {
  const [open, setOpen] = useState(false)
  const [query, setQuery] = useState('')
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const searchRef = useRef<HTMLInputElement>(null)

  const recentProjects = useMemo(() => {
    const ordered = [...projects].sort((a, b) => (b.lastOpenedAt ?? b.createdAt) - (a.lastOpenedAt ?? a.createdAt))
    return filterProjectsByQuery(ordered, query)
  }, [projects, query])

  const triggerLabel = disambiguateProjectLabel(project, projects)
  const hasEnvironments = Boolean(environments && environments.length > 0 && onSelectEnvironment)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    searchRef.current?.focus()

    const handleMouseDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', handleMouseDown)
    document.addEventListener('keydown', handleKeyDown)
    return () => {
      document.removeEventListener('mousedown', handleMouseDown)
      document.removeEventListener('keydown', handleKeyDown)
    }
  }, [open])

  return (
    <div ref={containerRef} className="relative inline-flex items-center px-1">
      <button
        ref={triggerRef}
        type="button"
        data-testid="project-folder-trigger"
        aria-haspopup="dialog"
        aria-expanded={open}
        title={project.repoPath}
        onClick={() => {
          setQuery('')
          setOpen((prev) => !prev)
        }}
        className="inline-flex h-7 max-w-full cursor-pointer items-center gap-1.5 rounded-md px-2 text-meta font-medium text-muted-foreground transition-colors duration-150 hover:bg-shell-hover hover:text-foreground"
      >
        <Folder aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="truncate">{triggerLabel}</span>
      </button>

      {open && (
        <div
          role="dialog"
          aria-label="Select repository"
          className="project-chat-folder-menu flex w-[340px] max-w-[calc(100vw-32px)] flex-col gap-1.5 p-2"
        >
          <div className="relative flex items-center">
            <Search aria-hidden="true" className="pointer-events-none absolute left-2.5 size-3.5 text-muted-foreground" />
            <input
              ref={searchRef}
              type="search"
              role="searchbox"
              aria-label="Search repositories"
              value={query}
              onChange={(event) => setQuery(event.target.value)}
              placeholder="Search path or name"
              className="h-8 w-full rounded-control border border-field bg-surface pl-8 pr-2.5 text-meta text-foreground placeholder:text-muted-foreground"
            />
          </div>

          <div className="flex max-h-[220px] flex-col gap-0.5 overflow-y-auto" role="listbox" aria-label="Recent repositories">
            {recentProjects.length === 0 ? (
              <p className="px-2.5 py-2 text-meta text-muted-foreground">No matching repositories.</p>
            ) : (
              recentProjects.map((item) => {
                const selected = item.id === project.id
                return (
                  <button
                    key={item.id}
                    type="button"
                    role="option"
                    aria-selected={selected}
                    onClick={() => {
                      setOpen(false)
                      if (item.id !== project.id) {
                        onSelectProject(item)
                      }
                      triggerRef.current?.focus()
                    }}
                    className={`flex w-full cursor-pointer items-start justify-between gap-2 rounded-md px-2.5 py-1.5 text-left transition-colors duration-150 hover:bg-shell-hover ${
                      selected ? 'bg-shell-active text-shell-active-fg' : 'text-foreground'
                    }`}
                  >
                    <span className="flex min-w-0 flex-1 flex-col gap-0.5">
                      <span className="truncate text-ui font-medium">{item.name}</span>
                      <span className="truncate font-mono text-code text-muted-foreground">{item.repoPath}</span>
                    </span>
                    {selected && <Check aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-primary" />}
                  </button>
                )
              })
            )}
          </div>

          {hasEnvironments && environments && (
            <div className="border-t border-shell-divider pt-1.5">
              <p className="px-2.5 pb-1 text-meta font-semibold text-muted-foreground">Environment</p>
              <div role="radiogroup" aria-label="Environment" className="flex flex-col gap-0.5">
                {environments.map((env) => {
                  const selected = env.id === selectedEnvironmentId
                  return (
                    <button
                      key={env.id}
                      type="button"
                      role="radio"
                      aria-checked={selected}
                      onClick={() => onSelectEnvironment?.(env.id)}
                      className={`flex w-full cursor-pointer items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-left text-meta transition-colors duration-150 hover:bg-shell-hover ${
                        selected ? 'bg-shell-active text-shell-active-fg' : 'text-foreground'
                      }`}
                    >
                      <span className="flex min-w-0 flex-col">
                        <span className="truncate font-medium">{env.label}</span>
                        {env.detail && <span className="truncate text-muted-foreground">{env.detail}</span>}
                      </span>
                      {selected && <Check aria-hidden="true" className="size-3.5 shrink-0 text-primary" />}
                    </button>
                  )
                })}
              </div>
            </div>
          )}

          <div className="border-t border-shell-divider pt-1">
            <button
              type="button"
              onClick={() => {
                setOpen(false)
                onAddProject()
              }}
              className="flex w-full cursor-pointer items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-meta font-medium text-foreground transition-colors duration-150 hover:bg-shell-hover"
            >
              <FolderPlus aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
              <span>Open repository</span>
            </button>
          </div>
        </div>
      )}
    </div>
  )
}
