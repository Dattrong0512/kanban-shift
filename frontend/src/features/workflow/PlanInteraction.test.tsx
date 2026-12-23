import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { PlanSection } from './PlanSection'
import { ReviewQuestions } from './ReviewQuestions'
import type { Plan, ReviewResult } from './workflowApi'

describe('Plan decisions', () => {
  it('keeps drafts across tabs and submits exclusive choices alone', async () => {
    const review = { id: 'choices-1', kind: 'plan', planVersion: 2, revision: 1, ticketVersion: 3, questions: [
      { id: 'F-1', kind: 'question', text: 'Which fields?', format: 'multiple',
        options: [{ id: 'n', label: 'Name' }, { id: 'none', label: 'Neither', exclusive: true }] },
    ] } as unknown as ReviewResult
    const onAnswer = vi.fn().mockResolvedValue(true)
    const form = <ReviewQuestions review={review} busy={false} onAnswer={onAnswer} />
    const first = render(form)
    fireEvent.click(screen.getByLabelText('Name'))
    first.unmount()
    render(form)
    expect(screen.getByLabelText('Name')).toBeChecked()
    fireEvent.click(screen.getByLabelText('Neither'))
    expect(screen.getByLabelText('Name')).not.toBeChecked()
    fireEvent.click(screen.getByRole('button', { name: 'Answer & implement' }))
    await waitFor(() => expect(onAnswer).toHaveBeenCalledWith([{ findingId: 'F-1', answer: '', optionIds: ['none'] }], { ticketVersion: 3, revision: 1, planVersion: 2, reviewId: 'choices-1' }))
  })

  it('opens the exact repeated paragraph and preserves the source', () => {
    const markdown = 'Repeat\n\n## Middle\n\nRepeat'
    const plan = { version: 2, markdown, acMapping: [] } as unknown as Plan
    render(<PlanSection plan={plan} ticketId="test" canEdit busy={false} onSave={vi.fn()} />)
    fireEvent.click(screen.getAllByText('Repeat').at(-1) as HTMLElement)
    const editor = screen.getByLabelText<HTMLTextAreaElement>('Plan text')
    expect(editor).toHaveFocus()
    expect(editor.selectionStart).toBe(markdown.lastIndexOf('Repeat'))
    expect(editor).toHaveValue(markdown)
    fireEvent.keyDown(editor, { key: 'Escape' })
    expect(screen.queryByLabelText('Plan text')).toBeNull()
  })
})
