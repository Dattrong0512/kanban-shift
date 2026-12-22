import { describe, expect, it } from 'vitest'

const sources = import.meta.glob<string>('../**/*.{ts,tsx}', { query: '?raw', import: 'default', eager: true })

/** UI guidelines: text uses text-meta, text-ui, text-body, text-title, text-heading or text-code. */
const FORBIDDEN = /\btext-(?:\[[\d.]+(?:px|rem|em)\]|(?:xs|sm|base|lg|xl|\dxl)\b)/g

describe('type scale', () => {
  it('never hard-codes a text size', () => {
    const offenders = Object.entries(sources)
      .filter(([path]) => !/\.test\.tsx?$/.test(path))
      .flatMap(([path, source]) => (source.match(FORBIDDEN) ?? []).map((match) => `${path}: ${match}`))

    expect(Object.keys(sources).length).toBeGreaterThan(100)
    expect(offenders).toEqual([])
  })
})
