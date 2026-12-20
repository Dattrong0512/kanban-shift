import { CheckCircle2, CircleDot, ShieldCheck, Wrench, XCircle, type LucideIcon } from 'lucide-react'
import { Markdown } from '../../components/Markdown'
import type { FindingFollowup, FindingThread, ReviewAnswer } from '../../lib/workflow'

const STATUS: Record<FindingFollowup['status'], { icon: LucideIcon; label: string; tone: string }> = {
  resolved: { icon: CheckCircle2, label: 'Resolved', tone: 'text-success' },
  still_open: { icon: CircleDot, label: 'Still open', tone: 'text-danger' },
  accepted: { icon: ShieldCheck, label: 'Accepted', tone: 'text-muted-foreground' },
}

interface Props {
  followups: FindingFollowup[]
  /** The findings as the reviewer saw them, with the producer's responses. */
  threads: FindingThread[]
  answers: ReviewAnswer[] | null
}

/** D11 dialogue history of one review: implementer response → reviewer re-check per finding id, and the user's answers. */
export function FindingFollowups({ followups, threads, answers }: Props) {
  if (followups.length === 0 && threads.length === 0 && !answers?.length) {
    return null
  }

  const ids = [...new Set([...threads.map((t) => t.finding.id), ...followups.map((f) => f.id)])]

  return (
    <div className="mt-2 flex flex-col gap-2 text-[13px]">
      {ids.length > 0 && (
        <div>
          <p className="text-[12px] font-semibold text-muted-foreground">Earlier findings re-checked</p>
          <ul className="mt-1.5 flex flex-col gap-1.5">
            {ids.map((id) => {
              const thread = threads.find((t) => t.finding.id === id)
              const followup = followups.find((f) => f.id === id)
              const s = followup ? STATUS[followup.status] : { icon: XCircle, label: 'Not re-checked', tone: 'text-danger' }
              const title = thread?.finding.title ?? followup?.title ?? id
              return (
                <li key={id} className="rounded-card border border-border bg-surface p-2 text-[12px]">
                  <p className="flex flex-wrap items-center gap-x-2">
                    <span className={`inline-flex items-center gap-1 font-semibold ${s.tone}`}>
                      <s.icon aria-hidden="true" className="size-3.5" /> {s.label}
                    </span>
                    <span className="font-medium text-foreground">{title}</span>
                    <span className="font-mono text-[12.5px] text-muted-foreground">{id}</span>
                  </p>
                  {thread?.response && (
                    <p className="mt-1 flex items-start gap-1 text-muted-foreground">
                      <Wrench aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
                      <span>
                        Implementer: {thread.response.status === 'fixed' ? 'fixed' : "won't fix"} — {thread.response.note}
                      </span>
                    </p>
                  )}
                  {followup?.note && <Markdown text={`Reviewer: ${followup.note}`} className="mt-1 text-[12px] text-muted-foreground" />}
                </li>
              )
            })}
          </ul>
        </div>
      )}
      {answers && answers.length > 0 && (
        <div>
          <p className="text-[12px] font-semibold text-muted-foreground">Your answers</p>
          <ul className="mt-1 flex flex-col gap-1 text-[12px]">
            {answers.map((a) => (
              <li key={a.findingId} className="flex gap-2">
                <span className="font-mono text-[12.5px] text-muted-foreground">{a.findingId}</span>
                <span>{a.answer}</span>
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  )
}
