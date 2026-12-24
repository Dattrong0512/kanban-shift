import { useEffect, useState } from 'react'
import { Loader2, ShieldAlert, ShieldCheck } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { Card, CardTitle } from '../../shared/ui/Card'
import { Disclosure } from '../../shared/ui/Disclosure'
import { DiffView } from '../git/DiffView'
import { approveTestChanges, getTestChanges, rejectTestChanges, type TestChanges, type TestFileChange } from '../workflow/workflowApi'
import type { TestPanelProps } from './panelProps'

const STATUS_LABEL: Record<TestFileChange['status'], string> = {
  modified: 'Changed',
  renamed: 'Renamed',
  deleted: 'Deleted',
}

const fileCount = (count: number) => `${count} ${count === 1 ? 'file' : 'files'}`

function ChangedFile({ file, open }: { file: TestFileChange; open: boolean }) {
  const name = file.oldPath ? `${file.oldPath} → ${file.path}` : file.path

  return (
    <Disclosure title={`${STATUS_LABEL[file.status]}: ${name}`} defaultOpen={open} className="min-w-0 break-all">
      {file.patch === null || file.patch === undefined ? (
        <p className="text-ui text-muted-foreground">This change is too large to show here. Open it in Changes.</p>
      ) : (
        <DiffView diff={{ path: file.path, oldPath: file.oldPath, binary: false, tooLarge: false, untracked: false, patch: file.patch, lines: 0 }} />
      )}
    </Disclosure>
  )
}

/**
 * D35: changes to tests that existed before the ticket. While the ticket waits it asks for a decision; later it keeps the final changes
 * visible, also when the user let the AI update an outdated test.
 */
export function TestProtectionCard({ ticketId, ticket }: TestPanelProps) {
  const { workflow, busy, error, run } = ticket
  const [changes, setChanges] = useState<TestChanges | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [reload, setReload] = useState(0)
  const waiting = workflow?.reason === 'testProtection' && workflow.substate === 'awaitingUser'
  const visible = waiting || (!!workflow?.workspacePath && ['testing', 'codeReview', 'done'].includes(workflow.column))
  // Read again when the workflow moved on: the files may differ since then.
  const state = workflow ? `${workflow.column}:${workflow.substate}:${workflow.reason ?? ''}:${workflow.tests[0]?.id ?? ''}` : ''

  useEffect(() => {
    if (!visible) {
      return
    }

    let active = true

    getTestChanges(ticketId)
      .then((next) => {
        if (active) {
          setChanges(next)
          setLoadError(null)
        }
      })
      .catch((e: unknown) => {
        if (active) {
          setLoadError(apiErrorMessage(e, 'Could not read the changes to existing tests.'))
        }
      })

    return () => {
      active = false
    }
  }, [ticketId, visible, state, reload])

  if (!visible) {
    return null
  }

  const files = changes?.files ?? []

  if (!waiting) {
    if (changes?.status !== 'approved' || files.length === 0) {
      return null
    }

    return (
      <Disclosure title="Changes to existing tests" summary={`${fileCount(files.length)} · approved`}>
        <div className="flex min-w-0 flex-col gap-3">
          <p className="flex items-start gap-2 text-ui text-muted-foreground">
            <ShieldCheck aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-success" />
            <span>{changes.approvedSource === 'testUpdate' ? 'AI updated these tests after you approved the update.' : 'You approved these changes.'}</span>
          </p>
          {files.map((file) => (
            <ChangedFile key={file.path} file={file} open={files.length === 1} />
          ))}
        </div>
      </Disclosure>
    )
  }

  const unknown = changes?.status === 'unknown'
  const decide = async (action: typeof approveTestChanges, hash: string) => {
    if (!(await run(() => action(ticketId, hash)))) {
      setReload((value) => value + 1)
    }
  }

  return (
    <Card as="section" aria-label="Test protection" padding="md" className="border-warning/45">
      <div className="flex min-w-0 flex-col gap-3">
        <div className="flex items-start gap-2">
          <ShieldAlert aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          <div className="flex min-w-0 flex-col gap-0.5">
            <CardTitle>{unknown ? 'Check the existing tests' : 'Existing tests changed'}</CardTitle>
            <p className="text-ui text-muted-foreground">
              {unknown
                ? 'KanbanShift does not know where this ticket started, so it cannot tell whether existing tests changed. Look at Changes, then approve.'
                : 'The AI changed tests or test settings that were there before this ticket. The tests run only after you approve these exact changes.'}
            </p>
          </div>
        </div>

        {!changes && !loadError && (
          <p role="status" className="flex items-center gap-2 text-ui text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Reading the changes
          </p>
        )}

        {files.map((file, index) => (
          <ChangedFile key={`${file.path}:${changes?.hash ?? ''}`} file={file} open={index === 0} />
        ))}

        {(loadError ?? error) && (
          <p role="alert" className="text-ui text-danger">
            {loadError ?? error}
          </p>
        )}

        <div className="flex flex-wrap items-center gap-2">
          {changes?.hash ? (
            <>
              <Button variant="primary" disabled={busy} onClick={() => void decide(approveTestChanges, changes.hash!)}>
                Approve
              </Button>
              {!unknown && (
                <Button variant="secondary" disabled={busy} onClick={() => void decide(rejectTestChanges, changes.hash!)}>
                  Let AI fix it
                </Button>
              )}
            </>
          ) : (
            loadError && (
              <Button variant="secondary" onClick={() => setReload((value) => value + 1)}>
                Try again
              </Button>
            )
          )}
        </div>
        {!unknown && changes?.hash && <p className="text-meta text-muted-foreground">Let AI fix it: the AI restores the tests and changes the code instead.</p>}
      </div>
    </Card>
  )
}
