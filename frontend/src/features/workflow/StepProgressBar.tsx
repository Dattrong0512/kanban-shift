import { AlertTriangle, Check, Circle, Hand, Loader2, PauseCircle } from 'lucide-react'
import { COLUMNS, type Column, type Substate } from './workflowApi'

/** Workflow steps after Backlog: Explain → Plan → Plan Review → Implement → Testing → Code Review → Done. */
const WORKFLOW_STEPS = COLUMNS.slice(1)

interface Props {
  column: Column
  substate: Substate
  waiting?: boolean
}

/** Horizontal step progress bar for the Ticket Overview tab. Highlights the active step cleanly without repeating status text. */
export function StepProgressBar({ column, substate, waiting = false }: Props) {
  const currentIndex = WORKFLOW_STEPS.findIndex((s) => s.id === column)
  const isDone = column === 'done' && substate === 'idle'

  return (
    <nav aria-label="Workflow progress" className="@container">
      <ol className="grid grid-cols-7">
        {WORKFLOW_STEPS.map((step, index) => {
          const completed = isDone || (currentIndex >= 0 && index < currentIndex)
          const active = !isDone && index === currentIndex
          const lineBeforeComplete = isDone || (currentIndex >= 0 && index <= currentIndex)
          const lineAfterComplete = isDone || (currentIndex >= 0 && index < currentIndex)

          let nodeClass = 'border-border bg-card text-muted-foreground'
          let icon = <Circle aria-hidden="true" className="size-2.5 fill-current" />

          if (completed) {
            nodeClass = 'border-success bg-success/12 text-success'
            icon = <Check aria-hidden="true" className="size-3.5" />
          } else if (active) {
            if (substate === 'blocked') {
              nodeClass = 'border-danger bg-danger/12 text-danger ring-2 ring-danger/25'
              icon = <AlertTriangle aria-hidden="true" className="size-3.5" />
            } else if (substate === 'awaitingUser') {
              nodeClass = 'border-warning bg-warning/12 text-warning ring-2 ring-warning/25'
              icon = <Hand aria-hidden="true" className="size-3.5" />
            } else if (substate === 'interrupted') {
              nodeClass = 'border-warning bg-warning/12 text-warning ring-2 ring-warning/25'
              icon = <PauseCircle aria-hidden="true" className="size-3.5" />
            } else if (substate === 'running' && !waiting) {
              nodeClass = 'border-running bg-running/12 text-running ring-2 ring-running/25'
              icon = <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
            } else {
              nodeClass = 'border-primary bg-primary/12 text-primary ring-2 ring-primary/25'
              icon = <Circle aria-hidden="true" className="size-2.5 fill-current" />
            }
          }

          const currentStep = active || (isDone && step.id === 'done')

          return (
            <li
              key={step.id}
              aria-current={currentStep ? 'step' : undefined}
              className="flex flex-col items-center gap-1.5 text-center"
            >
              <div className="flex w-full items-center">
                <span
                  aria-hidden="true"
                  className={`h-[2px] flex-1 transition-colors duration-150 ease-out ${
                    index === 0 ? 'invisible' : lineBeforeComplete ? 'bg-success/60' : 'bg-border'
                  }`}
                />
                <span
                  className={`flex size-6 shrink-0 items-center justify-center rounded-full border transition-colors duration-150 ease-out ${nodeClass}`}
                >
                  {icon}
                </span>
                <span
                  aria-hidden="true"
                  className={`h-[2px] flex-1 transition-colors duration-150 ease-out ${
                    index === WORKFLOW_STEPS.length - 1 ? 'invisible' : lineAfterComplete ? 'bg-success/60' : 'bg-border'
                  }`}
                />
              </div>
              <span
                className={`text-meta leading-tight ${currentStep ? '' : 'hidden @min-[480px]:block'} ${
                  currentStep
                    ? 'font-semibold text-foreground'
                    : completed
                      ? 'font-medium text-muted-foreground'
                      : 'text-muted-foreground'
                }`}
              >
                {step.label}
              </span>
            </li>
          )
        })}
      </ol>
    </nav>
  )
}
