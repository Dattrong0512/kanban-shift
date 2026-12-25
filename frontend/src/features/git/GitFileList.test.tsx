import { fireEvent, render, screen, within } from '@testing-library/react'
import { expect, it, vi } from 'vitest'
import { GitFileList } from './GitFileList'

it('stages a resolved conflict but offers no undo for it', () => {
  const onStage = vi.fn()
  render(
    <GitFileList
      rootPath="C:/repo"
      files={[{ path: 'src/app.cs', originalPath: null, indexStatus: 'U', worktreeStatus: 'U', kind: 'conflicted' }]}
      branchFiles={null}
      baseRef={null}
      activePath={null}
      stageBlocked={null}
      onStage={onStage}
      undoBlocked={null}
      onUndo={vi.fn()}
      onOpen={vi.fn()}
    />,
  )
  const conflicts = within(screen.getByRole('region', { name: 'Conflicts' }))
  fireEvent.click(conflicts.getByRole('button', { name: 'Stage src/app.cs' }))
  expect(onStage).toHaveBeenCalledWith(['src/app.cs'], true)
  expect(conflicts.queryByRole('button', { name: /Undo/ })).toBeNull()
})
