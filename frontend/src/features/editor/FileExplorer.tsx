import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react'
import { useVirtualizer } from '@tanstack/react-virtual'
import {
  ChevronDown,
  ChevronRight,
  FilePlus,
  Folder,
  FolderOpen,
  FolderPlus,
  Link2,
  Loader2,
  Pencil,
  RefreshCw,
  Search,
  Trash2,
  X,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { recycleBin } from '../../lib/platform'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { FIELD_INPUT_CLASS } from '../../shared/ui/Field'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { FileTypeIcon } from '../git/fileTypeIcon'
import { depthPaddingClass } from '../git/treeIndent'
import {
  createFileOrFolder,
  deleteEntries,
  findFiles,
  listDirectory,
  renameEntry,
  type FileEntry,
} from './filesApi'

interface FlatRow {
  entry: FileEntry
  depth: number
  expanded: boolean
  loading: boolean
}

export interface FileExplorerProps {
  projectId: string
  checkoutId: string
  activePath?: string | null
  onOpenFile: (path: string) => void
  className?: string
}

function parentFolder(path: string): string {
  const idx = path.lastIndexOf('/')
  return idx >= 0 ? path.slice(0, idx) : ''
}

function joinPath(folder: string, name: string): string {
  const clean = name.trim().replace(/^\/+|\/+$/g, '')
  return folder ? `${folder}/${clean}` : clean
}

export function FileExplorer({
  projectId,
  checkoutId,
  activePath = null,
  onOpenFile,
  className,
}: FileExplorerProps) {
  const [folders, setFolders] = useState<Record<string, FileEntry[]>>({})
  const [expanded, setExpanded] = useState<Set<string>>(() => new Set(['']))
  const [loadingFolders, setLoadingFolders] = useState<Set<string>>(() => new Set())
  const [error, setError] = useState<string | null>(null)
  const [selectedPath, setSelectedPath] = useState<string | null>(null)

  const [createMode, setCreateMode] = useState<{ folder: string; isFolder: boolean } | null>(null)
  const [createName, setCreateName] = useState('')
  const [renameTarget, setRenameTarget] = useState<FileEntry | null>(null)
  const [renameValue, setRenameValue] = useState('')
  const [deleteTarget, setDeleteTarget] = useState<FileEntry | null>(null)
  const [busy, setBusy] = useState(false)

  const [quickOpenVisible, setQuickOpenVisible] = useState(false)
  const scrollRef = useRef<HTMLDivElement | null>(null)
  const spacerRef = useRef<HTMLDivElement | null>(null)

  const loadFolder = useCallback(
    async (folderPath: string) => {
      setLoadingFolders((prev) => {
        const next = new Set(prev)
        next.add(folderPath)
        return next
      })
      setError(null)

      try {
        const response = await listDirectory(projectId, checkoutId, folderPath)
        setFolders((prev) => ({ ...prev, [folderPath]: response.entries }))
      } catch (err: unknown) {
        setError(apiErrorMessage(err, 'Could not load folder.'))
      } finally {
        setLoadingFolders((prev) => {
          const next = new Set(prev)
          next.delete(folderPath)
          return next
        })
      }
    },
    [projectId, checkoutId],
  )

  useEffect(() => {
    const controller = new AbortController()
    void listDirectory(projectId, checkoutId, '', controller.signal)
      .then((response) => {
        if (!controller.signal.aborted) {
          setFolders({ '': response.entries })
          setExpanded(new Set(['']))
          setError(null)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load folder.'))
        }
      })

    return () => controller.abort()
  }, [projectId, checkoutId])

  const rows = useMemo<FlatRow[]>(() => {
    const out: FlatRow[] = []

    const walk = (folderPath: string, depth: number) => {
      const entries = folders[folderPath] ?? []

      for (const entry of entries) {
        const isExpanded = entry.kind === 'folder' && expanded.has(entry.path)
        out.push({
          entry,
          depth,
          expanded: isExpanded,
          loading: loadingFolders.has(entry.path),
        })

        if (isExpanded) {
          walk(entry.path, depth + 1)
        }
      }
    }

    walk('', 0)
    return out
  }, [expanded, folders, loadingFolders])

  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: rows.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => 28,
    overscan: 12,
  })

  const totalSize = virtualizer.getTotalSize()

  useEffect(() => {
    if (spacerRef.current) {
      spacerRef.current.style.height = `${totalSize}px`
    }
  }, [totalSize])

  const toggleFolder = async (entry: FileEntry) => {
    const nextOpen = !expanded.has(entry.path)
    setExpanded((prev) => {
      const next = new Set(prev)

      if (nextOpen) {
        next.add(entry.path)
      } else {
        next.delete(entry.path)
      }

      return next
    })

    if (nextOpen && !folders[entry.path]) {
      await loadFolder(entry.path)
    }
  }

  const targetFolderForCreate = () => {
    if (!selectedPath) {
      return ''
    }

    const row = rows.find((r) => r.entry.path === selectedPath)

    if (row?.entry.kind === 'folder') {
      return row.entry.path
    }

    return parentFolder(selectedPath)
  }

  const submitCreate = async (event: React.FormEvent) => {
    event.preventDefault()

    if (!createMode || !createName.trim()) {
      return
    }

    const fullPath = joinPath(createMode.folder, createName)
    setBusy(true)
    setError(null)

    try {
      await createFileOrFolder(projectId, checkoutId, fullPath, createMode.isFolder)
      const folder = createMode.folder
      setCreateMode(null)
      setCreateName('')
      await loadFolder(folder)

      if (!createMode.isFolder) {
        onOpenFile(fullPath)
      }
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not create item.'))
    } finally {
      setBusy(false)
    }
  }

  const submitRename = async (event: React.FormEvent) => {
    event.preventDefault()

    if (!renameTarget || !renameValue.trim()) {
      return
    }

    const folder = parentFolder(renameTarget.path)
    const nextPath = joinPath(folder, renameValue)

    if (nextPath === renameTarget.path) {
      setRenameTarget(null)
      return
    }

    setBusy(true)
    setError(null)

    try {
      await renameEntry(projectId, checkoutId, renameTarget.path, nextPath)
      setRenameTarget(null)
      setRenameValue('')
      await loadFolder(folder)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not rename item.'))
    } finally {
      setBusy(false)
    }
  }

  const confirmDelete = async () => {
    if (!deleteTarget) {
      return
    }

    const folder = parentFolder(deleteTarget.path)
    setBusy(true)
    setError(null)

    try {
      await deleteEntries(projectId, checkoutId, [deleteTarget.path])
      setDeleteTarget(null)
      await loadFolder(folder)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not delete item.'))
    } finally {
      setBusy(false)
    }
  }

  const rootLoading = !folders[''] && !error
  const virtualItems = virtualizer.getVirtualItems()
  const visibleItems =
    virtualItems.length > 0
      ? virtualItems
      : rows.slice(0, 80).map((_, index) => ({
          index,
          key: rows[index]!.entry.path,
          start: index * 28,
          size: 28,
        }))

  return (
    <section
      aria-label="File explorer"
      className={`flex min-h-0 flex-1 flex-col overflow-hidden bg-surface ${className ?? ''}`}
    >
      <div className="flex shrink-0 items-center justify-between gap-1 border-b border-border px-2 py-1.5">
        <span className="truncate text-meta font-semibold text-muted-foreground">Files</span>
        <div className="flex shrink-0 items-center gap-0.5">
          <Button
            variant="icon"
            aria-label="Quick open file"
            onClick={() => setQuickOpenVisible(true)}
            className="size-7"
          >
            <Search aria-hidden="true" className="size-3.5" />
          </Button>
          <Button
            variant="icon"
            aria-label="New file"
            onClick={() => {
              setCreateMode({ folder: targetFolderForCreate(), isFolder: false })
              setCreateName('')
            }}
            className="size-7"
          >
            <FilePlus aria-hidden="true" className="size-3.5" />
          </Button>
          <Button
            variant="icon"
            aria-label="New folder"
            onClick={() => {
              setCreateMode({ folder: targetFolderForCreate(), isFolder: true })
              setCreateName('')
            }}
            className="size-7"
          >
            <FolderPlus aria-hidden="true" className="size-3.5" />
          </Button>
          <Button
            variant="icon"
            aria-label="Refresh files"
            onClick={() => void loadFolder('')}
            className="size-7"
          >
            <RefreshCw aria-hidden="true" className="size-3.5" />
          </Button>
        </div>
      </div>

      {createMode && (
        <form onSubmit={(event) => void submitCreate(event)} className="flex items-center gap-1 border-b border-border bg-card p-2">
          <input
            type="text"
            autoFocus
            value={createName}
            onChange={(event) => setCreateName(event.target.value)}
            placeholder={createMode.isFolder ? 'New folder name' : 'New file name'}
            aria-label={createMode.isFolder ? 'New folder name' : 'New file name'}
            className={`${FIELD_INPUT_CLASS} h-7 text-meta`}
          />
          <Button type="submit" variant="primary" disabled={busy || !createName.trim()} className="h-7 px-2 text-meta">
            Create
          </Button>
          <Button variant="icon" aria-label="Cancel create" onClick={() => setCreateMode(null)} className="size-7">
            <X aria-hidden="true" className="size-3.5" />
          </Button>
        </form>
      )}

      {renameTarget && (
        <form onSubmit={(event) => void submitRename(event)} className="flex items-center gap-1 border-b border-border bg-card p-2">
          <input
            type="text"
            autoFocus
            value={renameValue}
            onChange={(event) => setRenameValue(event.target.value)}
            aria-label={`Rename ${renameTarget.name}`}
            className={`${FIELD_INPUT_CLASS} h-7 text-meta`}
          />
          <Button type="submit" variant="primary" disabled={busy || !renameValue.trim()} className="h-7 px-2 text-meta">
            Rename
          </Button>
          <Button variant="icon" aria-label="Cancel rename" onClick={() => setRenameTarget(null)} className="size-7">
            <X aria-hidden="true" className="size-3.5" />
          </Button>
        </form>
      )}

      {error && (
        <div className="border-b border-border p-2">
          <CalmError
            message={error}
            actionLabel="Retry"
            actionIcon={RefreshCw}
            onAction={() => void loadFolder('')}
          />
        </div>
      )}

      <div ref={scrollRef} role="tree" aria-label="Repository files" className="min-h-0 flex-1 overflow-y-auto px-1 py-1">
        {rootLoading ? (
          <div role="status" className="flex items-center justify-center gap-2 p-4 text-meta text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            <span>Loading files…</span>
          </div>
        ) : rows.length === 0 ? (
          <p className="p-4 text-center text-meta text-muted-foreground">No files in this folder.</p>
        ) : (
          <div ref={spacerRef} className="relative w-full">
            {visibleItems.map((item) => {
              const row = rows[item.index]

              if (!row) {
                return null
              }

              const { entry, depth, expanded: isExpanded, loading } = row
              const isSelected = activePath === entry.path || selectedPath === entry.path

              return (
                <div
                  key={entry.path}
                  ref={(el) => {
                    if (el && virtualItems.length > 0) {
                      el.className = `group absolute inset-x-0 top-0 flex h-7 items-center gap-1 rounded-control pr-1 ${
                        isSelected ? 'bg-muted ring-1 ring-border' : 'hover:bg-muted/60'
                      } ${entry.ignored ? 'opacity-60' : ''}`
                      el.style.transform = `translateY(${item.start}px)`
                    }
                  }}
                  role="treeitem"
                  aria-expanded={entry.kind === 'folder' ? isExpanded : undefined}
                  aria-selected={isSelected}
                  className={`group flex h-7 items-center gap-1 rounded-control pr-1 ${
                    isSelected ? 'bg-muted ring-1 ring-border' : 'hover:bg-muted/60'
                  } ${entry.ignored ? 'opacity-60' : ''}`}
                >
                  <button
                    type="button"
                    onClick={() => {
                      setSelectedPath(entry.path)

                      if (entry.kind === 'folder') {
                        void toggleFolder(entry)
                      } else {
                        onOpenFile(entry.path)
                      }
                    }}
                    className={`flex h-full min-w-0 flex-1 cursor-pointer items-center gap-1.5 text-left ${depthPaddingClass(depth)}`}
                  >
                    {entry.kind === 'folder' ? (
                      <>
                        {loading ? (
                          <Loader2 aria-hidden="true" className="size-3.5 shrink-0 animate-spin text-muted-foreground motion-reduce:animate-none" />
                        ) : isExpanded ? (
                          <ChevronDown aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                        ) : (
                          <ChevronRight aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                        )}
                        {isExpanded ? (
                          <FolderOpen aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                        ) : (
                          <Folder aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                        )}
                      </>
                    ) : entry.kind === 'link' ? (
                      <Link2 aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                    ) : (
                      <FileTypeIcon path={entry.path} />
                    )}
                    <span className="min-w-0 flex-1 truncate font-mono text-code text-foreground">
                      {entry.name}
                    </span>
                  </button>

                  <div className="flex shrink-0 items-center gap-0.5 opacity-0 transition-opacity focus-within:opacity-100 group-hover:opacity-100">
                    <button
                      type="button"
                      aria-label={`Rename ${entry.name}`}
                      title={`Rename ${entry.name}`}
                      onClick={() => {
                        setRenameTarget(entry)
                        setRenameValue(entry.name)
                      }}
                      className="inline-flex size-5 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-card hover:text-foreground"
                    >
                      <Pencil aria-hidden="true" className="size-3" />
                    </button>
                    <button
                      type="button"
                      aria-label={`Delete ${entry.name}`}
                      title={`Delete ${entry.name}`}
                      onClick={() => setDeleteTarget(entry)}
                      className="inline-flex size-5 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-card hover:text-danger"
                    >
                      <Trash2 aria-hidden="true" className="size-3" />
                    </button>
                  </div>
                </div>
              )
            })}
          </div>
        )}
      </div>

      {deleteTarget && (
        <DeleteConfirmDialog
          entry={deleteTarget}
          busy={busy}
          onConfirm={() => void confirmDelete()}
          onClose={() => setDeleteTarget(null)}
        />
      )}

      {quickOpenVisible && (
        <QuickOpenDialog
          projectId={projectId}
          checkoutId={checkoutId}
          onOpenFile={(path) => {
            setQuickOpenVisible(false)
            onOpenFile(path)
          }}
          onClose={() => setQuickOpenVisible(false)}
        />
      )}
    </section>
  )
}

function DeleteConfirmDialog({
  entry,
  busy,
  onConfirm,
  onClose,
}: {
  entry: FileEntry
  busy: boolean
  onConfirm: () => void
  onClose: () => void
}) {
  const id = useId()
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({
    open: true,
    busy,
    onCancel: onClose,
  })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby={`${id}-title`}
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <h2 id={`${id}-title`} className="flex items-center gap-2 text-title font-medium text-foreground">
          <Trash2 aria-hidden="true" className="size-5 text-danger" />
          <span>Delete {entry.kind === 'folder' ? 'folder' : 'file'}?</span>
        </h2>
        <p className="text-ui text-muted-foreground">
          Move <code className="font-mono text-code text-foreground">{entry.path}</code> to {recycleBin}?
        </p>
        <div className="flex justify-end gap-2">
          <Button ref={initialFocusRef} variant="secondary" disabled={busy} onClick={onClose}>
            Cancel
          </Button>
          <Button variant="primary" disabled={busy} onClick={onConfirm}>
            {busy ? 'Deleting…' : 'Delete'}
          </Button>
        </div>
      </section>
    </div>
  )
}

function QuickOpenDialog({
  projectId,
  checkoutId,
  onOpenFile,
  onClose,
}: {
  projectId: string
  checkoutId: string
  onOpenFile: (path: string) => void
  onClose: () => void
}) {
  const id = useId()
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLInputElement>({
    open: true,
    onCancel: onClose,
  })
  const [query, setQuery] = useState('')
  const [paths, setPaths] = useState<string[]>([])
  const [truncated, setTruncated] = useState(false)
  const [resolvedQuery, setResolvedQuery] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [activeIndex, setActiveIndex] = useState(0)
  const loading = resolvedQuery !== query

  useEffect(() => {
    const controller = new AbortController()

    void findFiles(projectId, checkoutId, query.trim(), 50, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) {
          setPaths(res.paths)
          setTruncated(res.truncated)
          setActiveIndex(0)
          setError(null)
          setResolvedQuery(query)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not search files.'))
          setResolvedQuery(query)
        }
      })

    return () => controller.abort()
  }, [projectId, checkoutId, query])

  const handleKeyDown = (event: React.KeyboardEvent<HTMLInputElement>) => {
    if (event.key === 'ArrowDown') {
      event.preventDefault()
      setActiveIndex((i) => Math.min(i + 1, Math.max(0, paths.length - 1)))
    } else if (event.key === 'ArrowUp') {
      event.preventDefault()
      setActiveIndex((i) => Math.max(i - 1, 0))
    } else if (event.key === 'Enter' && paths[activeIndex]) {
      event.preventDefault()
      onOpenFile(paths[activeIndex]!)
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-start justify-center bg-foreground/25 p-8 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={`${id}-title`}
        className="flex max-h-[70vh] w-full max-w-lg flex-col overflow-hidden rounded-dialog border border-border bg-card shadow-card-drag"
      >
        <div className="flex items-center gap-2 border-b border-border p-3">
          <Search aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <label id={`${id}-title`} htmlFor={`${id}-input`} className="sr-only">
            Quick open file
          </label>
          <input
            ref={initialFocusRef}
            id={`${id}-input`}
            type="text"
            value={query}
            onChange={(event) => setQuery(event.target.value)}
            onKeyDown={handleKeyDown}
            placeholder="Type a file name…"
            className={`${FIELD_INPUT_CLASS} h-8 border-transparent bg-transparent px-1`}
          />
          <Button variant="icon" aria-label="Close quick open" onClick={onClose} className="size-7">
            <X aria-hidden="true" className="size-4" />
          </Button>
        </div>

        <div className="min-h-0 flex-1 overflow-y-auto p-2">
          {loading ? (
            <p role="status" className="flex items-center gap-2 p-3 text-meta text-muted-foreground">
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              <span>Searching…</span>
            </p>
          ) : error ? (
            <CalmError message={error} />
          ) : paths.length === 0 ? (
            <p className="p-3 text-meta text-muted-foreground">No matching files.</p>
          ) : (
            <ul role="listbox" aria-label="Matching files" className="flex flex-col gap-0.5">
              {paths.map((filePath, index) => (
                <li key={filePath} role="option" aria-selected={index === activeIndex}>
                  <button
                    type="button"
                    onClick={() => onOpenFile(filePath)}
                    className={`flex w-full cursor-pointer items-center gap-2 rounded-control px-2.5 py-1.5 text-left font-mono text-code ${
                      index === activeIndex ? 'bg-muted text-foreground' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
                    }`}
                  >
                    <FileTypeIcon path={filePath} />
                    <span className="min-w-0 flex-1 truncate">{filePath}</span>
                  </button>
                </li>
              ))}
            </ul>
          )}
          {truncated && !loading && (
            <p className="px-2.5 pt-2 text-meta text-muted-foreground">
              Showing first {paths.length} results. Narrow your search to see more.
            </p>
          )}
        </div>
      </section>
    </div>
  )
}
