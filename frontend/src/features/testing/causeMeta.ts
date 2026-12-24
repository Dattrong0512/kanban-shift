import { Bug, CircleHelp, History, MonitorX, ShieldAlert, Shuffle, TrendingDown, type LucideIcon } from 'lucide-react'
import type { ChipTone } from '../../shared/ui/Chip'
import type { TestCause } from '../workflow/workflowApi'

/** Icon and words of each cause, so colour is never the only sign. */
export const CAUSE_META: Record<TestCause, { label: string; icon: LucideIcon; tone: ChipTone }> = {
  codeBug: { label: 'Code bug', icon: Bug, tone: 'danger' },
  regression: { label: 'Regression', icon: TrendingDown, tone: 'danger' },
  testOutdated: { label: 'Test outdated', icon: History, tone: 'warning' },
  environment: { label: 'Environment', icon: MonitorX, tone: 'warning' },
  testProtection: { label: 'Test protection', icon: ShieldAlert, tone: 'warning' },
  flaky: { label: 'Flaky', icon: Shuffle, tone: 'warning' },
  unknown: { label: 'Cause unclear', icon: CircleHelp, tone: 'warning' },
}
