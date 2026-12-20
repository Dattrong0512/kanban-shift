import { expect, it } from 'vitest'
import { TerminalPalette } from './terminalPalette'

it('maps combined foreground and background controls across every write boundary', () => {
  const sequence = '\x1b[1;38;2;255;0;0;48:2::0:0:255mred\x1b[0m'
  for (let cut = 0; cut <= sequence.length; cut++) {
    const palette = new TerminalPalette()
    expect(palette.convert(sequence.slice(0, cut)) + palette.convert(sequence.slice(cut)))
      .toBe('\x1b[1;38;5;196;48;5;21mred\x1b[0m')
  }
})

it('passes palette indices and non-color commands through unchanged', () => {
  const palette = new TerminalPalette()
  const output = '\x1b[?2004h\x1b[38;5;38;2;1;3;4mtext\x1b[0m'
  expect(palette.convert(output)).toBe(output)
  expect(palette.convert('\x1b[38;2;')).toBe('')
  palette.reset()
  expect(palette.convert('new tail')).toBe('new tail')
})
