import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import * as api from './checkoutApi'
import { PullRequestPage } from './PullRequestPage'

vi.mock('./MultiFileDiffFeed', () => ({
  MultiFileDiffFeed: ({ viewKey }: { viewKey: string }) => <div data-testid="existing-diff-view">Diff for {viewKey}</div>,
}))

const CHECKOUT: api.GitCheckout = {
  id: 'chk-1',
  name: 'worktree-ks-10',
  path: 'C:/repo-wt',
  primary: false,
  branch: 'feature/ks-10',
  headSha: 'abc1234',
  holdsBase: false,
  ticketId: 'ticket-1',
  ticketKey: 'KS-10',
  locked: null,
  busy: null,
  missing: false,
}

afterEach(() => {
  localStorage.clear()
  vi.restoreAllMocks()
})

describe('PullRequestPage', () => {
  it('shows empty state with Create pull request when no PR exists', () => {
    render(
      <PullRequestPage
        projectId="proj-1"
        ticketId="ticket-1"
        checkout={CHECKOUT}
        initialSnapshot={null}
        initialPrepare={{
          provider: 'github',
          host: 'github.com',
          repository: 'owner/repo',
          remoteName: 'origin',
          cliAvailable: true,
          cliHint: 'gh auth login',
          remoteError: null,
          sourceBranch: 'feature/ks-10',
          targetBranch: 'main',
          hasChanges: false,
          hasUpstream: true,
          upstream: 'origin/feature/ks-10',
          ahead: 0,
          behind: 0,
          defaultCommitMessage: 'KS-10: Title',
          defaultTitle: 'KS-10: Title',
          defaultDescription: 'Summary',
          evidence: [],
          targetBranches: ['main'],
        }}
      />,
    )

    expect(screen.getByText('No pull request yet')).toBeVisible()
    expect(screen.getByRole('button', { name: 'Create pull request' })).toBeVisible()
  })

  it('renders GitHub layout with tabs, checks failed-first, Send failed checks to the agent, and existing diff view', async () => {
    const received: { ticketId: string; text: string }[] = []
    const listener = (event: Event) => {
      received.push((event as CustomEvent<{ ticketId: string; text: string }>).detail)
    }
    window.addEventListener('kanbanshift:chat-draft', listener)

    try {
      const snapshot: api.PullRequestSnapshot = {
        provider: 'github',
        host: 'github.com',
        repository: 'owner/repo',
        branch: 'feature/ks-10',
        number: 42,
        url: 'https://github.com/owner/repo/pull/42',
        state: 'Open',
        review: 'Changes Requested',
        head: 'deadbeef',
        checks: 'Failed',
        title: 'Add pull request page',
        body: '## Overview\n\nIncludes safe markdown <script>alert(1)</script>',
        draft: false,
        author: 'alice',
        sourceBranch: 'feature/ks-10',
        targetBranch: 'main',
        createdAt: '2026-12-20T10:00:00Z',
        updatedAt: '2026-12-20T11:00:00Z',
        commitCount: 2,
        additions: 80,
        deletions: 12,
        changedFiles: 4,
        labels: ['ui', 'git'],
        assignees: ['alice'],
        reviewers: [
          { name: 'Bob', login: 'bob', state: 'Changes Requested' },
          { name: 'Carol', login: 'carol', state: 'Approved' },
        ],
        mergeable: 'Conflicting',
        hasConflicts: true,
        commits: [
          { sha: '1111111', shortSha: '1111111', title: 'First commit', author: 'alice', committedAt: '2026-12-20T10:05:00Z' },
        ],
        checkRuns: [
          {
            name: 'lint',
            workflow: 'CI',
            status: 'Passed',
            startedAt: '2026-12-20T10:10:00Z',
            completedAt: '2026-12-20T10:11:00Z',
            url: 'https://github.com/owner/repo/runs/1',
          },
          {
            name: 'unit-tests',
            workflow: 'CI',
            status: 'Failed',
            startedAt: '2026-12-20T10:10:00Z',
            completedAt: '2026-12-20T10:12:30Z',
            url: 'https://github.com/owner/repo/runs/2',
          },
        ],
      }

      render(
        <PullRequestPage
          projectId="proj-1"
          ticketId="ticket-1"
          checkout={CHECKOUT}
          initialSnapshot={snapshot}
          initialPrepare={null}
        />,
      )

      expect(screen.getByText('Add pull request page')).toBeVisible()
      expect(screen.getByText('#42')).toBeVisible()
      expect(screen.getByText('Open')).toBeVisible()
      expect(screen.getByText(/wants to merge 2 commits into/)).toBeVisible()
      expect(screen.getByRole('button', { name: 'Copy branch feature/ks-10' })).toBeVisible()

      // Safe Markdown drops raw HTML script tags.
      expect(document.querySelector('script')).toBeNull()

      // Tabs follow GitHub naming.
      expect(screen.getByRole('tab', { name: /Conversation/ })).toBeVisible()
      expect(screen.getByRole('tab', { name: /Commits/ })).toBeVisible()
      expect(screen.getByRole('tab', { name: /Checks/ })).toBeVisible()
      expect(screen.getByRole('tab', { name: /Files changed/ })).toBeVisible()

      // Side column shows Reviewers, Assignees, Labels.
      expect(screen.getByText('Bob')).toBeVisible()
      expect(screen.getByText('Carol')).toBeVisible()
      expect(screen.getByText('ui')).toBeVisible()

      // Merge box shows conflicts and Open on GitHub link; NO merge button.
      expect(screen.getByText('Merge conflicts must be resolved')).toBeVisible()
      expect(screen.getAllByRole('link', { name: /Open on GitHub/ })[0]).toHaveAttribute(
        'href',
        'https://github.com/owner/repo/pull/42',
      )
      expect(screen.queryByRole('button', { name: /^Merge$/i })).toBeNull()

      // Failed checks appear first and Send failed checks puts name & link into ticket chat draft.
      const checkItems = screen.getAllByRole('listitem').filter((el) => el.textContent?.includes('unit-tests') || el.textContent?.includes('lint'))
      expect(checkItems[0]).toHaveTextContent('unit-tests')
      expect(checkItems[0]).toHaveTextContent('2m 30s')

      fireEvent.click(screen.getByRole('button', { name: 'Send failed checks to the agent' }))
      expect(localStorage.getItem('kanbanshift.chatDraft.ticket-1')).toContain('unit-tests')
      expect(localStorage.getItem('kanbanshift.chatDraft.ticket-1')).toContain('https://github.com/owner/repo/runs/2')
      expect(received).toHaveLength(1)
      expect(received[0]!.ticketId).toBe('ticket-1')

      // Files changed tab opens the existing diff view.
      fireEvent.click(screen.getByRole('tab', { name: /Files changed/ }))
      expect(await screen.findByTestId('existing-diff-view')).toBeVisible()
    } finally {
      window.removeEventListener('kanbanshift:chat-draft', listener)
    }
  })

  it('renders GitLab layout with Overview/Commits/Pipelines/Changes tabs and grouped pipeline stages', () => {
    const snapshot: api.PullRequestSnapshot = {
      provider: 'gitlab',
      host: 'gitlab.corp.test',
      repository: 'team/app',
      branch: 'feature/ks-10',
      number: 17,
      url: 'https://gitlab.corp.test/team/app/-/merge_requests/17',
      state: 'Merged',
      review: 'Approved',
      head: 'cafebabe',
      checks: 'Failed',
      title: 'GitLab merge request',
      body: 'Ready to merge',
      author: 'dana',
      sourceBranch: 'feature/ks-10',
      targetBranch: 'main',
      commitCount: 1,
      changedFiles: 3,
      labels: ['backend'],
      assignees: ['dana'],
      reviewers: [{ name: 'Erin', login: 'erin', state: 'Approved' }],
      mergeable: 'Mergeable',
      hasConflicts: false,
      pipelineUrl: 'https://gitlab.corp.test/team/app/-/pipelines/99',
      checkRuns: [
        {
          name: 'compile',
          workflow: 'build',
          status: 'Passed',
          startedAt: '2026-12-20T10:00:00Z',
          completedAt: '2026-12-20T10:00:45Z',
          url: 'https://gitlab.corp.test/team/app/-/jobs/1',
        },
        {
          name: 'integration',
          workflow: 'test',
          status: 'Failed',
          startedAt: '2026-12-20T10:01:00Z',
          completedAt: '2026-12-20T10:02:00Z',
          url: 'https://gitlab.corp.test/team/app/-/jobs/2',
        },
      ],
    }

    render(
      <PullRequestPage
        projectId="proj-1"
        ticketId="ticket-1"
        checkout={CHECKOUT}
        initialSnapshot={snapshot}
        initialPrepare={null}
      />,
    )

    expect(screen.getByText('!17')).toBeVisible()
    expect(screen.getByText('Merged')).toBeVisible()
    expect(screen.getByText(/Requested to merge/)).toBeVisible()
    expect(screen.getByRole('tab', { name: /Overview/ })).toBeVisible()
    expect(screen.getByRole('tab', { name: /Commits/ })).toBeVisible()
    expect(screen.getByRole('tab', { name: /Pipelines/ })).toBeVisible()
    expect(screen.getByRole('tab', { name: /Changes/ })).toBeVisible()
    expect(screen.getAllByRole('link', { name: /Open on GitLab/ })[0]).toHaveAttribute(
      'href',
      'https://gitlab.corp.test/team/app/-/merge_requests/17',
    )

    // Pipelines tab groups jobs by stage.
    fireEvent.click(screen.getByRole('tab', { name: /Pipelines/ }))
    expect(screen.getByRole('region', { name: 'Stage test' })).toBeVisible()
    expect(screen.getByRole('region', { name: 'Stage build' })).toBeVisible()
    expect(screen.getByRole('link', { name: 'Open log for integration' })).toHaveAttribute(
      'href',
      'https://gitlab.corp.test/team/app/-/jobs/2',
    )
  })
})
