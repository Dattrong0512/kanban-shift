import { describe, expect, it } from 'vitest'
import { plainMarkdown } from './plainMarkdown'

describe('plainMarkdown', () => {
  it('drops Markdown markers and keeps the words', () => {
    expect(plainMarkdown('## Goal\n\nLimit `POST /login` to **5 tries**.\n\n- See [the docs](https://example.com)\n1. Add tests')).toBe(
      'Goal Limit POST /login to 5 tries. See the docs Add tests',
    )
  })

  it('leaves ordinary text alone', () => {
    expect(plainMarkdown('Use snake_case_names and 2 * 3 * 4')).toBe('Use snake_case_names and 2 * 3 * 4')
  })
})
