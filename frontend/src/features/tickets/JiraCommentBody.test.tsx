import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { JiraCommentBody } from './JiraCommentBody'

describe('JiraCommentBody', () => {
  it('renders readable Markdown, collapsible indented Request/Response JSON with text nodes only, and safe click-to-view image links', () => {
    const body = [
      'Synthetic API check <script>alert(1)</script>',
      'Request: {"orderId":"ord-42","retry":true,"count":3}',
      'Response:\n```json\n{"status":"ok","error":null}\n```',
      '![trace screenshot](https://cdn.example.test/synthetic-trace.png)',
      '[attachment: mock-report.png]',
    ].join('\n\n')

    const { container } = render(
      <JiraCommentBody body={body} jiraUrl="https://example.atlassian.net/browse/SYNTH-10" />,
    )

    // No raw HTML execution and no auto-loaded <img> tags (D12 CSP).
    expect(container.querySelector('script')).toBeNull()
    expect(container.querySelector('img')).toBeNull()

    // Request and Response JSON blocks start collapsed and expand to indented token-colored text nodes.
    const reqToggle = screen.getByRole('button', { name: /Request JSON/i })
    expect(reqToggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(reqToggle)
    expect(reqToggle).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText('"orderId"')).toHaveClass('text-primary')
    expect(screen.getByText('"ord-42"')).toHaveClass('text-success')
    expect(screen.getByText('true')).toHaveClass('text-warning')
    expect(screen.getByText('3')).toHaveClass('text-running')

    const resToggle = screen.getByRole('button', { name: /Response JSON/i })
    fireEvent.click(resToggle)
    expect(screen.getByText('"status"')).toHaveClass('text-primary')
    expect(screen.getByText('null')).toHaveClass('text-warning')

    // External image link opens deliberately in a new tab with no referrer.
    const imageLink = screen.getByRole('link', { name: 'View image' })
    expect(imageLink).toHaveAttribute('href', 'https://cdn.example.test/synthetic-trace.png')
    expect(imageLink).toHaveAttribute('target', '_blank')
    expect(imageLink).toHaveAttribute('rel', 'noreferrer noopener')

    // Attachment-only ADF item offers Open in Jira fallback without inventing attachment URLs.
    expect(screen.getByText('mock-report.png')).toBeInTheDocument()
    const jiraLink = screen.getByRole('link', { name: 'Open in Jira' })
    expect(jiraLink).toHaveAttribute('href', 'https://example.atlassian.net/browse/SYNTH-10')
    expect(jiraLink).toHaveAttribute('rel', 'noreferrer noopener')
  })
})
