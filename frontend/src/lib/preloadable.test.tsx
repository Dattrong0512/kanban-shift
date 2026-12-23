import { act, render, screen } from '@testing-library/react'
import { Suspense } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { preloadable } from './preloadable'

const Hello = ({ name }: { name: string }) => <p>Hello {name}</p>

describe('preloadable', () => {
  it('shows the screen at once when its code is already there', async () => {
    const load = vi.fn(() => Promise.resolve({ default: Hello }))
    const Screen = preloadable(load)
    await Screen.preload()
    render(
      <Suspense fallback="Loading">
        <Screen name="Ada" />
      </Suspense>,
    )
    expect(screen.getByText('Hello Ada')).toBeInTheDocument()
    expect(load).toHaveBeenCalledTimes(1)
  })

  it('falls back to the loading state, then stays mounted when a preload finishes later', async () => {
    let finish: (module: { default: typeof Hello }) => void = () => undefined
    const Screen = preloadable(() => new Promise<{ default: typeof Hello }>((resolve) => (finish = resolve)))
    const { rerender } = render(
      <Suspense fallback="Loading">
        <Screen name="Ada" />
      </Suspense>,
    )
    expect(screen.getByText('Loading')).toBeInTheDocument()
    await act(async () => finish({ default: Hello }))
    const shown = screen.getByText('Hello Ada')
    rerender(
      <Suspense fallback="Loading">
        <Screen name="Bo" />
      </Suspense>,
    )
    expect(screen.getByText('Hello Bo')).toBe(shown)
  })

  it('tries again after a failed preload', async () => {
    const load = vi.fn(() => Promise.resolve({ default: Hello })).mockRejectedValueOnce(new Error('offline'))
    const Screen = preloadable(load)
    await Screen.preload()
    await Screen.preload()
    expect(load).toHaveBeenCalledTimes(2)
  })
})
