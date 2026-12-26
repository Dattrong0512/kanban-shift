import { useCallback, useEffect, useRef, useState } from 'react'
import {
  AlertTriangle,
  Columns2,
  Loader2,
  MessageSquarePlus,
  RefreshCw,
  Rows2,
  Save,
} from 'lucide-react'
import type * as Monaco from 'monaco-editor'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import type { ReviewComment } from '../comments/commentsApi'
import {
  keepMine,
  openEditorFile,
  refreshOpenFileHashes,
  reloadFromDisk,
  saveEditorFile,
  updateDraft,
  useEditorFile,
} from './editorStore'
import { languageForPath, loadMonaco } from './monaco'

export interface DiffEditorProps {
  projectId: string
  checkoutId: string
  path: string
  /** The older version. Null when the file has no changes: both sides then show the file. */
  originalContent: string | null
  readOnly?: boolean
  comments?: readonly ReviewComment[]
  onStartComment?: (target: { path: string; side: 'old' | 'new'; line: number }) => void
  onSelectComment?: (comment: ReviewComment) => void
  onSaved?: (path: string) => void
  className?: string
}

export function DiffEditor({
  projectId,
  checkoutId,
  path,
  originalContent,
  readOnly = false,
  comments = [],
  onStartComment,
  onSelectComment,
  onSaved,
  className,
}: DiffEditorProps) {
  const file = useEditorFile(projectId, checkoutId, path)
  const realtime = useRealtime()
  const [sideBySide, setSideBySide] = useState(true)
  const [hoveredLine, setHoveredLine] = useState<{ side: 'old' | 'new'; line: number } | null>(null)
  const [editorVersion, setEditorVersion] = useState(0)
  const [monacoError, setMonacoError] = useState<string | null>(null)

  const containerRef = useRef<HTMLDivElement | null>(null)
  const diffEditorRef = useRef<Monaco.editor.IStandaloneDiffEditor | null>(null)
  const originalDecorationsRef = useRef<Monaco.editor.IEditorDecorationsCollection | null>(null)
  const modifiedDecorationsRef = useRef<Monaco.editor.IEditorDecorationsCollection | null>(null)
  const applyingRemoteRef = useRef(false)
  const commentsRef = useRef(comments)
  const onStartCommentRef = useRef(onStartComment)
  const onSelectCommentRef = useRef(onSelectComment)

  useEffect(() => {
    commentsRef.current = comments
    onStartCommentRef.current = onStartComment
    onSelectCommentRef.current = onSelectComment
  }, [comments, onSelectComment, onStartComment])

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

  const isLoading = !file || file.loading
  const isReadOnlyFile = readOnly || Boolean(file?.binary || file?.tooLarge)

  useEffect(() => {
    const container = containerRef.current

    if (!container || !file || file.loading || file.loadError) {
      return undefined
    }

    let disposed = false
    let diffEditor: Monaco.editor.IStandaloneDiffEditor | null = null
    let originalModel: Monaco.editor.ITextModel | null = null
    let modifiedModel: Monaco.editor.ITextModel | null = null

    void loadMonaco()
      .then((monaco) => {
        if (disposed || !containerRef.current) {
          return
        }

        const language = languageForPath(path)
        originalModel = monaco.editor.createModel(originalContent ?? file.content, language)
        modifiedModel = monaco.editor.createModel(file.draft, language)

        diffEditor = monaco.editor.createDiffEditor(containerRef.current, {
          automaticLayout: true,
          originalEditable: false,
          readOnly: isReadOnlyFile,
          renderSideBySide: sideBySide,
          glyphMargin: true,
          minimap: { enabled: false },
          scrollBeyondLastLine: false,
          fontSize: 13.5,
          lineHeight: 20,
        })

        diffEditor.setModel({ original: originalModel, modified: modifiedModel })

        const modified = diffEditor.getModifiedEditor()
        const original = diffEditor.getOriginalEditor()

        modifiedDecorationsRef.current = modified.createDecorationsCollection()
        originalDecorationsRef.current = original.createDecorationsCollection()

        modified.onDidChangeModelContent(() => {
          if (applyingRemoteRef.current) {
            return
          }

          updateDraft(projectId, checkoutId, path, modified.getValue())
        })

        modified.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => {
          void handleSave()
        })

        const wireMargin = (editor: Monaco.editor.IStandaloneCodeEditor, side: 'old' | 'new') => {
          editor.onMouseMove((event) => {
            const line = event.target.position?.lineNumber

            if (line) {
              setHoveredLine({ side, line })
            }
          })

          editor.onMouseDown((event) => {
            const line = event.target.position?.lineNumber

            if (!line) {
              return
            }

            if (
              event.target.type === monaco.editor.MouseTargetType.GUTTER_GLYPH_MARGIN ||
              event.target.type === monaco.editor.MouseTargetType.GUTTER_LINE_NUMBERS
            ) {
              const existing = commentsRef.current.find((c) => c.path === path && c.side === side && (c.currentLine ?? c.line) === line)

              if (existing && onSelectCommentRef.current) {
                onSelectCommentRef.current(existing)
                return
              }

              onStartCommentRef.current?.({ path, side, line })
            }
          })
        }

        wireMargin(original, 'old')
        wireMargin(modified, 'new')

        diffEditorRef.current = diffEditor
        setMonacoError(null)
        // Comments are drawn by their own effect, which must run again for a new editor.
        setEditorVersion((version) => version + 1)
      })
      .catch((err: unknown) => {
        if (!disposed) {
          setMonacoError(err instanceof Error ? err.message : 'Could not load diff editor.')
        }
      })

    return () => {
      disposed = true
      originalDecorationsRef.current = null
      modifiedDecorationsRef.current = null
      diffEditorRef.current = null
      diffEditor?.dispose()
      originalModel?.dispose()
      modifiedModel?.dispose()
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [projectId, checkoutId, path, originalContent, file?.loading, file?.loadError, isReadOnlyFile])

  useEffect(() => {
    diffEditorRef.current?.updateOptions({ renderSideBySide: sideBySide })
  }, [sideBySide])

  const fileDraft = file?.draft

  useEffect(() => {
    const modified = diffEditorRef.current?.getModifiedEditor()

    if (!modified || fileDraft === undefined) {
      return
    }

    if (modified.getValue() !== fileDraft) {
      applyingRemoteRef.current = true
      modified.setValue(fileDraft)
      applyingRemoteRef.current = false
    }
  }, [fileDraft])

  useEffect(() => {
    const fileComments = comments.filter((c) => c.path === path)

    const toDecoration = (comment: ReviewComment): Monaco.editor.IModelDeltaDecoration => ({
      range: {
        startLineNumber: comment.currentLine ?? comment.line,
        startColumn: 1,
        endLineNumber: comment.currentLine ?? comment.line,
        endColumn: 1,
      },
      options: {
        glyphMarginClassName: comment.outdated ? 'bg-warning/40' : 'bg-primary/40',
        glyphMarginHoverMessage: { value: `${comment.author}: ${comment.body}` },
      },
    })

    originalDecorationsRef.current?.set(fileComments.filter((c) => c.side === 'old').map(toDecoration))
    modifiedDecorationsRef.current?.set(fileComments.filter((c) => c.side === 'new').map(toDecoration))
  }, [comments, path, editorVersion])

  const commentLineCount = comments.filter((c) => c.path === path).length

  return (
    <section
      aria-label={`Diff editor for ${path}`}
      onKeyDown={(event) => {
        if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
          event.preventDefault()
          void handleSave()
        }
      }}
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
          {commentLineCount > 0 && (
            <span className="shrink-0 text-meta text-muted-foreground">
              {commentLineCount} {commentLineCount === 1 ? 'comment' : 'comments'}
            </span>
          )}
        </div>

        <div className="flex shrink-0 items-center gap-1.5">
          {onStartComment && hoveredLine && (
            <Button
              variant="ghost"
              aria-label={`Add comment on line ${hoveredLine.line}`}
              onClick={() => onStartComment({ path, side: hoveredLine.side, line: hoveredLine.line })}
              className="h-7 px-2 text-meta"
            >
              <MessageSquarePlus aria-hidden="true" className="size-3.5" />
              <span>+ Line {hoveredLine.line}</span>
            </Button>
          )}

          <div role="group" aria-label="Diff layout" className="flex items-center rounded-control border border-border bg-card p-0.5">
            <button
              type="button"
              aria-pressed={sideBySide}
              onClick={() => setSideBySide(true)}
              className={`inline-flex h-6 cursor-pointer items-center gap-1 rounded-control px-2 text-meta ${
                sideBySide ? 'bg-muted font-medium text-foreground' : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              <Columns2 aria-hidden="true" className="size-3.5" />
              <span>Side by side</span>
            </button>
            <button
              type="button"
              aria-pressed={!sideBySide}
              onClick={() => setSideBySide(false)}
              className={`inline-flex h-6 cursor-pointer items-center gap-1 rounded-control px-2 text-meta ${
                !sideBySide ? 'bg-muted font-medium text-foreground' : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              <Rows2 aria-hidden="true" className="size-3.5" />
              <span>Inline</span>
            </button>
          </div>

          {!isReadOnlyFile && (
            <Button
              variant="primary"
              onClick={() => void handleSave()}
              disabled={!file?.dirty || file?.saving}
              aria-label="Save file"
              className="h-7 px-2.5 text-meta"
            >
              {file?.saving ? (
                <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
              ) : (
                <Save aria-hidden="true" className="size-3.5" />
              )}
              <span>{file?.saving ? 'Saving…' : 'Save'}</span>
            </Button>
          )}
        </div>
      </header>

      {file?.changedOnDisk && (
        <div
          role="alert"
          className="flex flex-wrap items-center justify-between gap-2 border-b border-warning/40 bg-tint-amber px-3 py-2 text-meta text-foreground"
        >
          <div className="flex items-center gap-2">
            <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
            <span className="font-medium">Changed on disk</span>
            <span className="text-muted-foreground">Your unsaved edits were kept.</span>
          </div>
          <div className="flex items-center gap-1.5">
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

      {onStartComment && commentLineCount === 0 && !hoveredLine && (
        <div className="flex items-center justify-between border-b border-border bg-surface/60 px-3 py-1 text-meta text-muted-foreground">
          <span>Click a line number margin to add a comment.</span>
          <button
            type="button"
            onClick={() => onStartComment({ path, side: 'new', line: 1 })}
            className="inline-flex cursor-pointer items-center gap-1 text-link hover:underline"
          >
            <MessageSquarePlus aria-hidden="true" className="size-3.5" />
            <span>Add comment</span>
          </button>
        </div>
      )}

      {isLoading ? (
        <div role="status" className="flex flex-1 items-center justify-center gap-2 p-6 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading diff…</span>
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
      ) : (
        <div ref={containerRef} data-testid="monaco-diff-editor" className="min-h-0 flex-1 overflow-hidden" />
      )}
    </section>
  )
}
