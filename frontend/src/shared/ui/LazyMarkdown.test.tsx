import { render, screen } from '@testing-library/react'
import { expect, it } from 'vitest'
import { LazyMarkdown } from './LazyMarkdown'

it('shows the text as it is until the Markdown code is there, and then the formatted text', async () => {
  const { container, rerender } = render(<LazyMarkdown text={'\u001b[1mRun\u001b[0m **now** <b>raw</b>'} />)
  expect(container).toHaveTextContent('Run **now** <b>raw</b>')
  expect(container.querySelector('b')).toBeNull()

  expect(await screen.findByText('now', { selector: 'strong' }, { timeout: 5000 })).toBeInTheDocument()

  rerender(<LazyMarkdown text="**later** on" />)
  expect(screen.getByText('later', { selector: 'strong' })).toBeInTheDocument()
})
