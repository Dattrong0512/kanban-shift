import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import type { ProviderModel } from '../../lib/providers'
import { DEFAULT_CHOICE, ModelEffortPicker, effectiveModel, effortLabel } from './ModelEffortPicker'

const MODELS: ProviderModel[] = [
  { id: 'sonnet', displayName: 'Sonnet', isDefault: true, efforts: ['low', 'medium', 'high'], defaultEffort: 'medium' },
  { id: 'opus', displayName: 'Opus', isDefault: false, efforts: ['medium', 'high', 'max'], defaultEffort: 'high' },
  { id: 'haiku', displayName: 'Haiku', isDefault: false, efforts: [], defaultEffort: null },
]

describe('ModelEffortPicker', () => {
  it('renders nothing when the CLI reported no models', () => {
    const { container } = render(<ModelEffortPicker idPrefix="empty" models={[]} value={DEFAULT_CHOICE} onChange={vi.fn()} />)
    expect(container).toBeEmptyDOMElement()
  })

  it('renders model and reasoning selects with CLI defaults and labels', () => {
    render(<ModelEffortPicker idPrefix="test" models={MODELS} value={DEFAULT_CHOICE} onChange={vi.fn()} />)

    const modelSelect = screen.getByLabelText('Model') as HTMLSelectElement
    const effortSelect = screen.getByLabelText('Reasoning') as HTMLSelectElement
    expect(modelSelect.value).toBe('')
    expect(effortSelect.value).toBe('')
    expect(screen.getByRole('option', { name: 'Default (Sonnet)' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Default (Medium)' })).toBeInTheDocument()
    expect(effortLabel('xhigh')).toBe('Extra high')
    expect(effectiveModel(MODELS, DEFAULT_CHOICE)?.id).toBe('sonnet')
  })

  it('keeps compatible reasoning effort on model switch and clears incompatible effort', () => {
    const onChange = vi.fn()
    const { rerender } = render(<ModelEffortPicker idPrefix="switch" models={MODELS} value={{ model: 'sonnet', effort: 'high' }} onChange={onChange} />)

    fireEvent.change(screen.getByLabelText('Model'), { target: { value: 'opus' } })
    expect(onChange).toHaveBeenLastCalledWith({ model: 'opus', effort: 'high' })

    rerender(<ModelEffortPicker idPrefix="switch" models={MODELS} value={{ model: 'sonnet', effort: 'low' }} onChange={onChange} />)
    fireEvent.change(screen.getByLabelText('Model'), { target: { value: 'opus' } })
    expect(onChange).toHaveBeenLastCalledWith({ model: 'opus', effort: '' })
  })

  it('hides the reasoning select when the chosen model reports no effort levels', () => {
    const onChange = vi.fn()
    render(<ModelEffortPicker idPrefix="haiku" models={MODELS} value={{ model: 'haiku', effort: '' }} onChange={onChange} />)

    expect(screen.getByLabelText('Model')).toBeInTheDocument()
    expect(screen.queryByLabelText('Reasoning')).not.toBeInTheDocument()
  })

  it('propagates effort changes and disabled state', () => {
    const onChange = vi.fn()
    const { rerender } = render(<ModelEffortPicker idPrefix="effort" models={MODELS} value={{ model: 'opus', effort: '' }} onChange={onChange} />)

    fireEvent.change(screen.getByLabelText('Reasoning'), { target: { value: 'max' } })
    expect(onChange).toHaveBeenCalledWith({ model: 'opus', effort: 'max' })

    rerender(<ModelEffortPicker idPrefix="effort" models={MODELS} value={{ model: 'opus', effort: 'max' }} onChange={onChange} disabled />)
    expect(screen.getByLabelText('Model')).toBeDisabled()
    expect(screen.getByLabelText('Reasoning')).toBeDisabled()
  })
})
