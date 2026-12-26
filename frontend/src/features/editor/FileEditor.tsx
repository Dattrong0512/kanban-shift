import { useCallback, useEffect, useRef, useState } from 'react'
import {
  AlertTriangle,
  FileWarning,
  GitCompare,
  Loader2,
  RefreshCw,
  Save,
  Search,
  ShieldAlert,
} from 'lucide-react'
import type * as Monaco from 'monaco-editor'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import {
  keepMine,
  openEditorFile,
  refreshOpenFileHashes,
  reloadFromDisk,
  saveEditorFile,
  toggleCompare,
  updateDraft,
  useEditorFile,
} from './editorStore'
import { languageForPath, loadMonaco } from './monaco'

export interface FileEditorProps {
  projectId: string
  checkoutId: string
  path: string
  readOnly?: boolean
  onSaved?: (path: string) => void
  className?: string
}

export function FileEditor({
  projectId,
  checkoutId,
  path,
  readOnly = false,
  onSaved,
  className,
}: FileEditorProps) {
  const file = useEditorFile(projectId, checkoutId, path)
  const realtime = useRealtime()
  const containerRef = useRef<HTMLDivElement | null>(null)
  const compareRef = useRef<HTMLDivElement | null>(null)
  const editorRef = useRef<Monaco.editor.IStandaloneCodeEditor | null>(null)
  const compareEditorRef = useRef<Monaco.editor.IStandaloneDiffEditor | null>(null)
  const applyingRemoteRef = useRef(false)
  const [monacoError, setMonacoError] = useState<string | null>(null)

  useEffect(() => {
    void openEditorFile(projectId, checkoutId, path)
  }, [projectId, checkoutId, path])

  const handleGitChanged = useCallback(() => {
    void refreshOpenFileHashes(projectId, checkoutId)
  }, [projectId, checkoutId])

  useRealtimeEvents(realtime, ['GitChanged'], projectId, handleGitChanged)

  const handleSave = useCallback(async () => {
    const ok = await saveEditorFile(projectId, checkoutId, path)

    if (ok) {
      onSaved?.(path)
    }
  }, [onSaved, path, projectId, checkoutId])

  const handleFindReplace = useCallback(() => {
    editorRef.current?.getAction('editor.action.startFindReplaceAction')?.run()
  }, [])

  const isBinary = file?.binary ?? false
  const isTooLarge = file?.tooLarge ?? false
  const isLoading = !file || file.loading
  const isCompare = Boolean(file?.compareOpen && file.diskContent !== null)
  const canEdit = !readOnly && !isBinary && !isTooLarge && !isLoading && !file?.loadError

  useEffect(() => {
    const container = containerRef.current

    if (!container || !file || file.loading || file.loadError || isBinary || isTooLarge || isCompare) {
      return undefined
    }

    let disposed = false
    let localEditor: Monaco.editor.IStandaloneCodeEditor | null = null
    let model: Monaco.editor.ITextModel | null = null

    void loadMonaco()
      .then((monaco) => {
        if (disposed || !containerRef.current) {
          return
        }

        const language = languageForPath(path)
        model = monaco.editor.createModel(file.draft, language)
        localEditor = monaco.editor.create(containerRef.current, {
          model,
          readOnly,
          automaticLayout: true,
          minimap: { enabled: false },
          scrollBeyondLastLine: false,
          fontSize: 13.5,
          lineHeight: 20,
          tabSize: 2,
          find: {
            addExtraSpaceOnTop: false,
            autoFindInSelection: 'never',
          },
        })

        localEditor.onDidChangeModelContent(() => {
          if (applyingRemoteRef.current || !localEditor) {
            return
          }

          updateDraft(projectId, checkoutId, path, localEditor.getValue())
        })

        localEditor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => {
          void handleSave()
        })

        localEditor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyH, () => {
          void localEditor?.getAction('editor.action.startFindReplaceAction')?.run()
        })

        editorRef.current = localEditor
        setMonacoError(null)
      })
      .catch((err: unknown) => {
        if (!disposed) {
          setMonacoError(err instanceof Error ? err.message : 'Could not load the editor.')
        }
      })

    return () => {
      disposed = true
      editorRef.current = null
      localEditor?.dispose()
      model?.dispose()
    }
    // Re-create only when switching file, load state, or compare mode.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [projectId, checkoutId, path, file?.loading, file?.loadError, isBinary, isTooLarge, isCompare, readOnly])

  const fileDraft = file?.draft

  useEffect(() => {
    const editor = editorRef.current

    if (!editor || fileDraft === undefined) {
      return
    }

    if (editor.getValue() !== fileDraft) {
      applyingRemoteRef.current = true
      editor.setValue(fileDraft)
      applyingRemoteRef.current = false
    }
  }, [fileDraft])

  const diskContent = file?.diskContent ?? null

  useEffect(() => {
    const container = compareRef.current

    if (!container || !isCompare || diskContent === null || fileDraft === undefined) {
      return undefined
    }

    let disposed = false
    let diffEditor: Monaco.editor.IStandaloneDiffEditor | null = null
    let originalModel: Monaco.editor.ITextModel | null = null
    let modifiedModel: Monaco.editor.ITextModel | null = null

    void loadMonaco()
      .then((monaco) => {
        if (disposed || !compareRef.current) {
          return
        }

        const language = languageForPath(path)
        originalModel = monaco.editor.createModel(diskContent, language)
        modifiedModel = monaco.editor.createModel(fileDraft, language)
        diffEditor = monaco.editor.createDiffEditor(compareRef.current, {
          automaticLayout: true,
          originalEditable: false,
          readOnly: true,
          renderSideBySide: true,
          minimap: { enabled: false },
          scrollBeyondLastLine: false,
        })
        diffEditor.setModel({ original: originalModel, modified: modifiedModel })
        compareEditorRef.current = diffEditor
      })
      .catch((err: unknown) => {
        if (!disposed) {
          setMonacoError(err instanceof Error ? err.message : 'Could not load the compare view.')
        }
      })

    return () => {
      disposed = true
      compareEditorRef.current = null
      diffEditor?.dispose()
      originalModel?.dispose()
      modifiedModel?.dispose()
    }
  }, [isCompare, diskContent, fileDraft, path])

  const handleContainerKeyDown = (event: React.KeyboardEvent<HTMLDivElement>) => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
      event.preventDefault()
      void handleSave()
    }
  }

  return (
    <section
      aria-label={`Editor for ${path}`}
      onKeyDown={handleContainerKeyDown}
      className={`flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden bg-background ${className ?? ''}`}
    >
      <header className="flex h-10 shrink-0 items-center justify-between gap-2 border-b border-border bg-surface px-3">
        <div className="flex min-w-0 items-center gap-2">
          <span className="truncate font-mono text-code text-foreground" title={path}>
            {path}
          </span>
          {file?.dirty && (
            <span className="shrink-0 rounded-pill border border-warning/40 bg-tint-amber px-2 py-0.5 text-meta font-medium text-foreground">
              Unsaved
            </span>
          )}
        </div>

        <div className="flex shrink-0 items-center gap-1.5">
          <Button
            variant="ghost"
            onClick={handleFindReplace}
            disabled={!canEdit || isCompare}
            aria-label="Find and replace"
            title="Find and replace (Ctrl+H)"
            className="h-7 px-2 text-meta"
          >
            <Search aria-hidden="true" className="size-3.5" />
            <span>Find</span>
          </Button>
          <Button
            variant="primary"
            onClick={() => void handleSave()}
            disabled={!canEdit || !file?.dirty || file?.saving}
            aria-label="Save file"
            title="Save file (Ctrl+S)"
            className="h-7 px-2.5 text-meta"
          >
            {file?.saving ? (
              <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
            ) : (
              <Save aria-hidden="true" className="size-3.5" />
            )}
            <span>{file?.saving ? 'Saving…' : 'Save'}</span>
          </Button>
        </div>
      </header>

      {file?.changedOnDisk && (
        <div
          role="alert"
          className="flex flex-wrap items-center justify-between gap-2 border-b border-warning/40 bg-tint-amber px-3 py-2 text-meta text-foreground"
        >
          <div className="flex min-w-0 items-center gap-2">
            <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
            <span className="font-medium">
              {file.deletedOnDisk ? 'Deleted on disk' : 'Changed on disk'}
            </span>
            <span className="text-muted-foreground">
              {file.deletedOnDisk
                ? 'This file was removed outside the editor. Your changes are safe.'
                : 'Your unsaved changes were kept.'}
            </span>
          </div>

          <div className="flex shrink-0 flex-wrap items-center gap-1.5">
            {!file.deletedOnDisk && (
              <Button
                variant="secondary"
                onClick={() => void toggleCompare(projectId, checkoutId, path)}
                className="h-7 px-2.5 text-meta"
              >
                <GitCompare aria-hidden="true" className="size-3.5" />
                <span>{file.compareOpen ? 'Hide compare' : 'Compare'}</span>
              </Button>
            )}
            {!file.deletedOnDisk && (
              <Button
                variant="secondary"
                onClick={() => void reloadFromDisk(projectId, checkoutId, path)}
                className="h-7 px-2.5 text-meta"
              >
                <RefreshCw aria-hidden="true" className="size-3.5" />
                <span>Reload</span>
              </Button>
            )}
            <Button
              variant="primary"
              onClick={() => keepMine(projectId, checkoutId, path)}
              className="h-7 px-2.5 text-meta"
            >
              <span>Keep mine</span>
            </Button>
          </div>
        </div>
      )}

      {file?.saveError && !file.changedOnDisk && (
        <div className="border-b border-border p-2">
          <CalmError message={file.saveError} />
        </div>
      )}

      {monacoError && (
        <div className="border-b border-border p-2">
          <CalmError message={monacoError} />
        </div>
      )}

      {isLoading ? (
        <div role="status" className="flex flex-1 items-center justify-center gap-2 p-6 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading file…</span>
        </div>
      ) : file.loadError ? (
        <div className="p-4">
          <CalmError
            message={file.loadError}
            actionLabel="Retry"
            actionIcon={RefreshCw}
            onAction={() => void openEditorFile(projectId, checkoutId, path, { force: true })}
          />
        </div>
      ) : isBinary ? (
        <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-ui text-muted-foreground">
          <FileWarning aria-hidden="true" className="size-6 text-warning" />
          <p className="font-medium text-foreground">Binary file — read only</p>
          <p className="text-meta">Binary files cannot be edited in the text editor.</p>
        </div>
      ) : isTooLarge ? (
        <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-ui text-muted-foreground">
          <ShieldAlert aria-hidden="true" className="size-6 text-warning" />
          <p className="font-medium text-foreground">File too large — read only</p>
          <p className="text-meta">This file exceeds the editor size limit ({file.size.toLocaleString()} bytes).</p>
        </div>
      ) : isCompare ? (
        <div ref={compareRef} data-testid="file-compare-editor" className="min-h-0 flex-1 overflow-hidden" />
      ) : (
        <div ref={containerRef} data-testid="file-monaco-editor" className="min-h-0 flex-1 overflow-hidden" />
      )}
    </section>
  )
}
