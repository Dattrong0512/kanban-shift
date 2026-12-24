import { CheckCircle2, MinusCircle, RefreshCw, XCircle, type LucideIcon } from 'lucide-react'
import type { TestCase, TestResult } from '../workflow/workflowApi'

export const CASE_STATUS: Record<TestCase['status'], { icon: LucideIcon; label: string; tone: string }> = {
  passed: { icon: CheckCircle2, label: 'Passed', tone: 'text-success' },
  failed: { icon: XCircle, label: 'Failed', tone: 'text-danger' },
  flaky: { icon: RefreshCw, label: 'Flaky', tone: 'text-warning' },
  skipped: { icon: MinusCircle, label: 'Skipped', tone: 'text-muted-foreground' },
}

export function formatDuration(ms: number): string {
  if (ms < 1000) {
    return `${Math.round(ms)}ms`
  }

  const seconds = ms / 1000

  if (seconds < 10) {
    return `${seconds.toFixed(1)}s`
  }

  const whole = Math.round(seconds)
  return whole < 60 ? `${whole}s` : `${Math.floor(whole / 60)}m ${whole % 60}s`
}

export function formatSize(bytes: number): string {
  if (bytes < 1024) {
    return `${bytes} B`
  }

  return bytes < 1024 * 1024 ? `${Math.round(bytes / 1024)} KB` : `${(bytes / 1024 / 1024).toFixed(1)} MB`
}

export interface RunTotals {
  passed: number
  failed: number
  flaky: number
  skipped: number
  total: number
  /** How many tests are stored and can be listed. */
  stored: number
  browsers: string[]
  notes: string[]
}

/** The totals of all commands of a run. They also count tests that were not stored. */
export function runTotals(run: TestResult): RunTotals {
  const totals: RunTotals = { passed: 0, failed: 0, flaky: 0, skipped: 0, total: 0, stored: 0, browsers: [], notes: [] }

  for (const { tests } of run.commands) {
    if (!tests) {
      continue
    }

    totals.passed += tests.passed
    totals.failed += tests.failed
    totals.flaky += tests.flaky
    totals.skipped += tests.skipped
    totals.stored += tests.stored
    totals.browsers.push(...tests.browsers.filter((b) => !totals.browsers.includes(b)))
    totals.notes.push(...tests.notes.filter((n) => !totals.notes.includes(n)))
  }

  totals.total = totals.passed + totals.failed + totals.flaky + totals.skipped
  return totals
}

/** "Run #5 · 24 tests · 32s · Chromium" */
export function runSummary(run: TestResult, totals: RunTotals): string {
  return [
    `Run #${run.runNumber ?? '?'}`,
    totals.total > 0 ? `${totals.total} ${totals.total === 1 ? 'test' : 'tests'}` : null,
    run.endedAt === null ? null : formatDuration(run.endedAt - run.startedAt),
    totals.browsers.length > 0 ? totals.browsers.slice(0, 3).join(', ') + (totals.browsers.length > 3 ? ` +${totals.browsers.length - 3}` : '') : null,
  ]
    .filter(Boolean)
    .join(' · ')
}
