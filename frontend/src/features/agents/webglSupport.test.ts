import { describe, expect, it, vi } from 'vitest'
import { detectSoftwareWebgl } from './webglSupport'

function canvasFactory(support: 'hardware' | 'software' | 'none') {
  const loseContext = vi.fn()
  const context = { getExtension: () => ({ loseContext }) }
  const createCanvas = () => ({
    getContext: (_id: string, attributes?: WebGLContextAttributes) => {
      if (support === 'none' || (support === 'software' && attributes?.failIfMajorPerformanceCaveat)) {
        return null
      }

      return context
    },
  })
  return { createCanvas: createCanvas as unknown as () => HTMLCanvasElement, loseContext }
}

describe('detectSoftwareWebgl', () => {
  it('is true only when WebGL works but the CPU draws it', () => {
    expect(detectSoftwareWebgl(canvasFactory('software').createCanvas)).toBe(true)
    expect(detectSoftwareWebgl(canvasFactory('hardware').createCanvas)).toBe(false)
    expect(detectSoftwareWebgl(canvasFactory('none').createCanvas)).toBe(false)
  })

  it('releases the contexts it opens and survives a browser that throws', () => {
    const { createCanvas, loseContext } = canvasFactory('software')
    detectSoftwareWebgl(createCanvas)
    expect(loseContext).toHaveBeenCalledTimes(1)
    expect(
      detectSoftwareWebgl(() => {
        throw new Error('blocked')
      }),
    ).toBe(false)
  })
})
