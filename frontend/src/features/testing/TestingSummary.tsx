import { Bug, FlaskConical, Sigma } from 'lucide-react'
import { Card, CardTitle, Chip } from '../../shared/ui'
import { overall, type LaneResult } from './testLanes'

interface Props {
  tests: LaneResult
  formal: LaneResult
  browser: LaneResult
}

/** The three kinds of test and what they say together. */
export function TestingSummary({ tests, formal, browser }: Props) {
  const lanes = [
    { name: 'Unit and integration tests', icon: FlaskConical, result: tests, target: 'test-lane-tests' },
    { name: 'Formal verification', icon: Sigma, result: formal, target: 'test-lane-formal' },
    { name: 'Browser QA', icon: Bug, result: browser, target: 'test-lane-browser' },
  ]

  return (
    <Card as="section" aria-label="Testing" className="@container flex shrink-0 flex-col gap-3">
      <div className="flex flex-wrap items-baseline gap-x-3 gap-y-1">
        <CardTitle serif>Testing</CardTitle>
        <p role="status" className="text-ui text-muted-foreground">
          {overall(lanes.map((l) => l.result))}
        </p>
      </div>
      <ul className="grid grid-cols-1 gap-2 @xl:grid-cols-3">
        {lanes.map(({ name, icon: Icon, result, target }) => (
          <li key={name}>
            <button
              type="button"
              onClick={() => document.getElementById(target)?.scrollIntoView({ block: 'start' })}
              className="flex h-full w-full cursor-pointer flex-col items-start gap-2 rounded-card border border-border bg-surface px-3 py-2.5 text-left transition-colors duration-150 ease-out hover:bg-muted/60"
            >
              <span className="inline-flex items-center gap-2 text-ui font-medium text-foreground">
                <Icon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
                {name}
              </span>
              <Chip tone={result.tone} icon={result.icon} spin={result.tone === 'running'}>
                {result.label}
              </Chip>
            </button>
          </li>
        ))}
      </ul>
    </Card>
  )
}
