import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  getEditorFile,
  handleDiskHashes,
  openEditorFile,
  resetEditorStoreForTests,
  saveEditorFile,
  updateDraft,
} from './editorStore'
import { DiffEditor } from './DiffEditor'
import { FileEditor } from './FileEditor'
import { FileExplorer } from './FileExplorer'

let mockEditorValue = ''
let mockOnChange: (() => void) | null = null
let mockMouseDown: ((event: { target: { type: number; position: { lineNumber: number } } }) => void) | null = null
const mockSetDecorations = vi.fn()
const mockUpdateOptions = vi.fn()

vi.mock('./monaco', () => ({
  languageForPath: () => 'typescript',
  loadMonaco: async () => ({
    KeyMod: { CtrlCmd: 1 },
    KeyCode: { KeyS: 2, KeyH: 3 },
    editor: {
      MouseTargetType: { GUTTER_GLYPH_MARGIN: 2, GUTTER_LINE_NUMBERS: 3 },
      createModel: (text: string) => {
        mockEditorValue = text
        return { dispose: vi.fn() }
      },
      create: () => ({
        getValue: () => mockEditorValue,
        setValue: (v: string) => {
          mockEditorValue = v
        },
        onDidChangeModelContent: (cb: () => void) => {
          mockOnChange = cb
        },
        addCommand: vi.fn(),
        getAction: () => ({ run: vi.fn() }),
        dispose: vi.fn(),
      }),
      createDiffEditor: () => ({
        setModel: vi.fn(),
        updateOptions: mockUpdateOptions,
        dispose: vi.fn(),
        getOriginalEditor: () => ({
          createDecorationsCollection: () => ({ set: mockSetDecorations }),
          onMouseMove: vi.fn(),
          onMouseDown: vi.fn(),
        }),
        getModifiedEditor: () => ({
          getValue: () => mockEditorValue,
          setValue: (v: string) => {
            mockEditorValue = v
          },
          createDecorationsCollection: () => ({ set: mockSetDecorations }),
          onDidChangeModelContent: (cb: () => void) => {
            mockOnChange = cb
          },
          addCommand: vi.fn(),
          onMouseMove: vi.fn(),
          onMouseDown: (cb: typeof mockMouseDown) => {
            mockMouseDown = cb
          },
        }),
      }),
    },
  }),
}))

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

beforeEach(() => {
  mockEditorValue = ''
  mockOnChange = null
  mockMouseDown = null
  mockSetDecorations.mockClear()
  mockUpdateOptions.mockClear()
})

afterEach(() => {
  resetEditorStoreForTests()
  vi.restoreAllMocks()
})

describe('editorStore', () => {
  it('reloads clean files on outside change and preserves dirty drafts', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = String(input)
      if (url.includes('/files/content')) {
        return jsonResponse({
          path: 'src/a.ts',
          content: 'const x = 1',
          hash: 'h1',
          size: 11,
          binary: false,
          tooLarge: false,
          eol: 'lf',
        })
      }
      return jsonResponse({})
    })

    await openEditorFile('p1', 'c1', 'src/a.ts')
    expect(getEditorFile('p1', 'c1', 'src/a.ts')?.draft).toBe('const x = 1')

    // Clean file reloads automatically when disk hash changes.
    fetchMock.mockResolvedValueOnce(
      jsonResponse({
        path: 'src/a.ts',
        content: 'const x = 2',
        hash: 'h2',
        size: 11,
        binary: false,
        tooLarge: false,
        eol: 'lf',
      }),
    )
    handleDiskHashes('p1', 'c1', { 'src/a.ts': 'h2' })
    await waitFor(() => {
      expect(getEditorFile('p1', 'c1', 'src/a.ts')?.content).toBe('const x = 2')
    })

    // Dirty file goes to changedOnDisk and never overwrites draft.
    updateDraft('p1', 'c1', 'src/a.ts', 'const x = 999')
    handleDiskHashes('p1', 'c1', { 'src/a.ts': 'h3' })
    const dirty = getEditorFile('p1', 'c1', 'src/a.ts')
    expect(dirty?.changedOnDisk).toBe(true)
    expect(dirty?.diskHash).toBe('h3')
    expect(dirty?.draft).toBe('const x = 999')
  })

  it('handles 409 file_changed on save without overwriting draft', async () => {
    vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        jsonResponse({
          path: 'src/b.ts',
          content: 'old',
          hash: 'h1',
          size: 3,
          binary: false,
          tooLarge: false,
          eol: 'lf',
        }),
      )
      .mockResolvedValueOnce(
        jsonResponse({ error: 'File changed', code: 'file_changed', currentHash: 'h9' }, 409),
      )

    await openEditorFile('p1', 'c1', 'src/b.ts')
    updateDraft('p1', 'c1', 'src/b.ts', 'mine')
    const ok = await saveEditorFile('p1', 'c1', 'src/b.ts')
    expect(ok).toBe(false)

    const file = getEditorFile('p1', 'c1', 'src/b.ts')
    expect(file?.changedOnDisk).toBe(true)
    expect(file?.diskHash).toBe('h9')
    expect(file?.draft).toBe('mine')
  })
})

describe('FileEditor', () => {
  it('shows Changed on disk bar with Compare, Reload, Keep mine after 409 save', async () => {
    vi.spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        jsonResponse({
          path: 'src/app.ts',
          content: 'hello',
          hash: 'h1',
          size: 5,
          binary: false,
          tooLarge: false,
          eol: 'lf',
        }),
      )
      .mockResolvedValueOnce(
        jsonResponse({ error: 'File changed', code: 'file_changed', currentHash: 'h2' }, 409),
      )

    render(<FileEditor projectId="p1" checkoutId="c1" path="src/app.ts" />)
    await screen.findByTestId('file-monaco-editor')

    mockEditorValue = 'edited'
    mockOnChange?.()
    await waitFor(() => expect(screen.getByText('Unsaved')).toBeVisible())

    fireEvent.click(screen.getByRole('button', { name: 'Save file' }))
    expect(await screen.findByText('Changed on disk')).toBeVisible()
    expect(screen.getByRole('button', { name: 'Compare' })).toBeVisible()
    expect(screen.getByRole('button', { name: 'Reload' })).toBeVisible()
    expect(screen.getByRole('button', { name: 'Keep mine' })).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Keep mine' }))
    expect(screen.queryByText('Changed on disk')).toBeNull()
    expect(getEditorFile('p1', 'c1', 'src/app.ts')?.draft).toBe('edited')
  })

  it('shows read-only notice for binary files', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      jsonResponse({
        path: 'img.png',
        content: null,
        hash: 'h1',
        size: 120,
        binary: true,
        tooLarge: false,
        eol: 'lf',
      }),
    )

    render(<FileEditor projectId="p1" checkoutId="c1" path="img.png" />)
    expect(await screen.findByText('Binary file — read only')).toBeVisible()
  })
})

describe('FileExplorer', () => {
  it('loads folders lazily, confirms delete, and supports quick open', async () => {
    const onOpenFile = vi.fn()
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = String(input)
      if (url.includes('/files/find')) {
        return jsonResponse({ paths: ['src/index.ts'], truncated: false })
      }
      if (url.includes('/files/delete')) {
        return new Response(null, { status: 204 })
      }
      if (url.includes('path=src')) {
        return jsonResponse({
          entries: [{ name: 'index.ts', path: 'src/index.ts', kind: 'file', size: 10, ignored: false }],
        })
      }
      return jsonResponse({
        entries: [{ name: 'src', path: 'src', kind: 'folder', size: 0, ignored: false }],
      })
    })

    render(<FileExplorer projectId="p1" checkoutId="c1" onOpenFile={onOpenFile} />)
    const folderBtn = await screen.findByRole('button', { name: 'src' })
    fireEvent.click(folderBtn)
    expect(await screen.findByRole('button', { name: 'index.ts' })).toBeVisible()

    // Quick open
    fireEvent.click(screen.getByRole('button', { name: 'Quick open file' }))
    const result = await screen.findByRole('button', { name: 'src/index.ts' })
    fireEvent.click(result)
    expect(onOpenFile).toHaveBeenCalledWith('src/index.ts')

    // Delete confirmation
    fireEvent.click(screen.getByRole('button', { name: 'Delete index.ts' }))
    expect(await screen.findByText('Delete file?')).toBeVisible()
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await waitFor(() => expect(screen.queryByText('Delete file?')).toBeNull())
  })
})

describe('DiffEditor', () => {
  it('toggles inline/side-by-side, renders comment markers, and starts a comment on margin click', async () => {
    const onStartComment = vi.fn()
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      jsonResponse({
        path: 'src/diff.ts',
        content: 'line 1\nline 2',
        hash: 'h1',
        size: 13,
        binary: false,
        tooLarge: false,
        eol: 'lf',
      }),
    )

    render(
      <DiffEditor
        projectId="p1"
        checkoutId="c1"
        path="src/diff.ts"
        originalContent="line 1"
        comments={[
          {
            id: 'c1',
            path: 'src/diff.ts',
            side: 'new',
            line: 2,
            endLine: 2,
            snippet: 'line 2',
            body: 'Check this',
            source: 'user',
            author: 'Alice',
            state: 'open',
            outdated: false,
            currentLine: 2,
            createdAt: 1,
            sentAt: null,
          },
        ]}
        onStartComment={onStartComment}
      />,
    )

    await screen.findByTestId('monaco-diff-editor')
    await waitFor(() => expect(mockSetDecorations).toHaveBeenCalledWith([expect.objectContaining({ range: expect.objectContaining({ startLineNumber: 2 }) })]))

    fireEvent.click(screen.getByRole('button', { name: 'Inline' }))
    expect(mockUpdateOptions).toHaveBeenCalledWith({ renderSideBySide: false })

    mockMouseDown?.({ target: { type: 2, position: { lineNumber: 1 } } })
    expect(onStartComment).toHaveBeenCalledWith({ path: 'src/diff.ts', side: 'new', line: 1 })
  })
})
