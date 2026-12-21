import { describe, expect, it } from 'vitest'
import {
  appendBoundedStream,
  appendBoundedStructuredStream,
  extractVisibleStreamText,
  formatReadableExplainStream,
  formatReadableStepStream,
} from './explainFormat'

describe('explainFormat', () => {
  it('bounds streamed output to the newest tail for plain prose', () => {
    const result = appendBoundedStream('abcdef', 'ghij', 6)
    expect(result).toBe('efghij')
  })

  it('bounds structured JSON output without clipping the opening brace', () => {
    const initial = '{"summary":"Start",'
    const result = appendBoundedStructuredStream(initial, '"acceptanceCriteria":["a","b","c"]}', 24)
    expect(result.startsWith('{')).toBe(true)
    expect(result.length).toBeLessThanOrEqual(24)
  })

  it('extracts readable summary and questions from completed Explain JSON', () => {
    const parsed = formatReadableExplainStream(
      JSON.stringify({
        summary: 'Add **ticket-first** Explain streaming.',
        acceptanceCriteria: [],
        questions: ['Should linked blockers pause Plan?'],
      }),
    )

    expect(parsed.summary).toBe('Add **ticket-first** Explain streaming.')
    expect(parsed.questions).toEqual(['Should linked blockers pause Plan?'])
    expect(parsed.rawFallback).toBeNull()
  })

  it('extracts partial summary and questions while fenced or whitespace-prefixed JSON streams', () => {
    const partial = '   ```json\n  {"summary":"Line one\\nLine two","acceptanceCriteria":[],"questions":["First question"'
    const parsed = formatReadableExplainStream(partial)

    expect(parsed.summary).toBe('Line one\nLine two')
    expect(parsed.questions).toEqual(['First question'])
    expect(parsed.rawFallback).toBeNull()
  })

  it('hides bare, clipped, or fenced JSON fragments instead of flashing raw JSON', () => {
    expect(formatReadableExplainStream('{"summ')).toEqual({ summary: null, questions: [], rawFallback: null })
    expect(formatReadableExplainStream('```json\n{"thought":"hidden"')).toEqual({ summary: null, questions: [], rawFallback: null })
    expect(formatReadableExplainStream('"acceptanceCriteria":["x"]}')).toEqual({ summary: null, questions: [], rawFallback: null })
    expect(formatReadableStepStream('```json\n{"verdict":"approved","findings":[{"id":"F-1"}]}\n```', 'codeReview')).toEqual({
      summary: null,
      questions: [],
      rawFallback: null,
    })
  })

  it('extracts markdown for plan and prose without leaking JSON fences', () => {
    expect(formatReadableStepStream('{"markdown":"## Plan\\n- Step 1","acMapping":[]}', 'plan')).toEqual({
      summary: '## Plan\n- Step 1',
      questions: [],
      rawFallback: null,
    })
    expect(formatReadableStepStream('Working through linked API details.', 'explain')).toEqual({
      summary: null,
      questions: [],
      rawFallback: 'Working through linked API details.',
    })
    expect(formatReadableStepStream('Checking context.\n```json\n{"secret":"x"}\n```', 'explain')).toEqual({
      summary: null,
      questions: [],
      rawFallback: 'Checking context.',
    })
  })

  it('drops hidden reasoning/thinking payloads from stream events', () => {
    expect(extractVisibleStreamText('delta', { channel: 'thinking', text: 'secret chain of thought' })).toBeNull()
    expect(extractVisibleStreamText('delta', { kind: 'reasoning', text: 'hidden' })).toBeNull()
    expect(extractVisibleStreamText('delta', { text: 'Visible text' })).toBe('Visible text')
  })
})
