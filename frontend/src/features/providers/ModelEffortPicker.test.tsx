import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import type { ProviderModel } from '../../lib/providers'
import { DEFAULT_CHOICE, ModelEffortPicker, effectiveModel, effortLabel } from './ModelEffortPicker'

const MODELS: ProviderModel[] = [
  { id: 'sonnet', displayName: 'Sonnet', description: 'Balanced coding model', isDefault: true, efforts: ['low', 'medium', 'high'], defaultEffort: 'medium' },
  { id: 'opus', displayName: 'Opus', description: 'Deep reasoning model', isDefault: false, efforts: ['medium', 'high', 'max', 'ultra', 'persistent'], defaultEffort: 'high' },
  { id: 'haiku', displayName: 'Haiku', description: 'Fast lightweight model', isDefault: false, efforts: [], defaultEffort: null },
]

describe('ModelEffortPicker', () => {
  it('never vanishes silently when models are empty and offers an inline Refresh button', () => {
    const onRefresh = vi.fn()
    render(
      <ModelEffortPicker
        idPrefix="empty"
        models={[]}
        unavailableReason="CLI did not return models"
        value={DEFAULT_CHOICE}
        onRefresh={onRefresh}
        onChange={vi.fn()}
      />,
    )

    expect(screen.getByText('Models unavailable')).toBeInTheDocument()
    expect(screen.getByText('CLI did not return models')).toBeVisible()
    const refreshButton = screen.getByRole('button', { name: 'Refresh' })
    fireEvent.click(refreshButton)
    expect(onRefresh).toHaveBeenCalledOnce()
  })

  it('renders model and reasoning selects with CLI defaults, labels, ultra/persistent efforts, and description tooltips', () => {
    render(<ModelEffortPicker idPrefix="test" models={MODELS} value={DEFAULT_CHOICE} onChange={vi.fn()} />)

    const modelSelect = screen.getByLabelText('Model') as HTMLSelectElement
    const effortSelect = screen.getByLabelText('Reasoning') as HTMLSelectElement
    expect(modelSelect.value).toBe('')
    expect(effortSelect.value).toBe('')
    expect(modelSelect.className).toContain('max-w-[260px]')
    expect(modelSelect.title).toContain('Balanced coding model')
    expect(screen.getByRole('option', { name: 'Default · Sonnet' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Default · Medium' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Opus' })).toHaveAttribute('title', 'Deep reasoning model')
    expect(effortLabel('xhigh')).toBe('Extra high')
    expect(effortLabel('ultra')).toBe('Ultra')
    expect(effortLabel('persistent')).toBe('Persistent')
    expect(effectiveModel(MODELS, DEFAULT_CHOICE)?.id).toBe('sonnet')
  })

  it('filters out synthetic default entries and shows full versioned model names and IDs without doubling Default', () => {
    const withSynthetic: ProviderModel[] = [
      { id: 'default', displayName: 'Default (recommended)', isDefault: true, efforts: ['low', 'medium', 'high'], defaultEffort: 'medium' },
      { id: 'claude-opus-4-6', displayName: 'Claude Opus 4.6', isDefault: false, efforts: ['low', 'medium', 'high', 'max'], defaultEffort: 'high' },
      { id: 'gpt-5.4', displayName: 'GPT-5.4 (gpt-5.4)', isDefault: false, efforts: ['medium', 'high', 'xhigh'], defaultEffort: 'high' },
    ]

    render(<ModelEffortPicker idPrefix="clean" models={withSynthetic} value={DEFAULT_CHOICE} onChange={vi.fn()} />)

    const options = screen.getAllByRole('option').map((o) => o.textContent)
    expect(options).not.toContain('Default (Default (recommended))')
    expect(options).not.toContain('Default (recommended)')
    expect(screen.getByRole('option', { name: 'Default · Claude Opus 4.6 (claude-opus-4-6)' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Claude Opus 4.6 (claude-opus-4-6)' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'GPT-5.4 (gpt-5.4)' })).toBeInTheDocument()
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

  it('shows disabled reasoning controls when a model has no adjustable efforts or belongs to Gemini CLI', () => {
    const { rerender } = render(
      <ModelEffortPicker idPrefix="haiku" providerKind="claudeCode" models={MODELS} value={{ model: 'haiku', effort: '' }} onChange={vi.fn()} />,
    )

    expect(screen.getByLabelText('Model')).toBeInTheDocument()
    const disabledReasoning = screen.getByLabelText('Reasoning') as HTMLSelectElement
    expect(disabledReasoning).toBeDisabled()
    expect(screen.getByRole('option', { name: 'Not adjustable for this model' })).toBeInTheDocument()

    const geminiModels: ProviderModel[] = [
      { id: 'gemini-2.5-pro', displayName: 'Gemini 2.5 Pro', description: 'Complex tasks', isDefault: true, efforts: [] },
    ]
    rerender(
      <ModelEffortPicker idPrefix="gemini" providerKind="geminiCli" models={geminiModels} value={DEFAULT_CHOICE} onChange={vi.fn()} />,
    )

    const geminiReasoning = screen.getByLabelText('Reasoning') as HTMLSelectElement
    expect(geminiReasoning).toBeDisabled()
    expect(screen.getByRole('option', { name: 'Set by Gemini CLI' })).toBeInTheDocument()
    expect(geminiReasoning.title).toContain('modelConfigs.customOverrides')
  })

  it('propagates effort changes including ultra/persistent and disabled state', () => {
    const onChange = vi.fn()
    const { rerender } = render(<ModelEffortPicker idPrefix="effort" models={MODELS} value={{ model: 'opus', effort: '' }} onChange={onChange} />)

    expect(screen.getByRole('option', { name: 'Ultra' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Persistent' })).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Reasoning'), { target: { value: 'ultra' } })
    expect(onChange).toHaveBeenCalledWith({ model: 'opus', effort: 'ultra' })

    rerender(<ModelEffortPicker idPrefix="effort" models={MODELS} value={{ model: 'opus', effort: 'ultra' }} onChange={onChange} disabled />)
    expect(screen.getByLabelText('Model')).toBeDisabled()
    expect(screen.getByLabelText('Reasoning')).toBeDisabled()
  })
})
