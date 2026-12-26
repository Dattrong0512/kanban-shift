// Plays a recording of the real app. Every answer and live event was written by the real server with sample data (e2e/record-demo.mjs).

export type Entry =
  | { at: number; kind: 'get'; url: string; status: number; body: number }
  | { at: number; kind: 'send'; url: string; method: string; status: number; body: number }
  | { at: number; kind: 'live'; target: string; body: number }
  /** What follows happens only when the visitor does it. */
  | { at: number; kind: 'start' }

export interface Recording {
  /** When it was recorded. Times move to now, so "2 min ago" stays true. */
  at: number
  /** Each different JSON text once. */
  bodies: string[]
  entries: Entry[]
}

export interface Answer {
  status: number
  body: string
}

/** Nobody waits longer than this for the next event. */
const LONGEST_PAUSE = 2500
const YEAR = 366 * 86_400_000

const withoutQuery = (url: string) => url.split('?')[0] ?? url

export class Player {
  private readonly start: number
  /** Everything before this entry has happened. */
  private position: number
  private timer: ReturnType<typeof setTimeout> | undefined

  constructor(
    private readonly recording: Recording,
    private readonly live: (target: string, message: unknown) => void,
  ) {
    const start = recording.entries.findIndex((entry) => entry.kind === 'start')
    this.start = start < 0 ? recording.entries.length : start
    this.position = this.start
  }

  /** The state now: the last recorded answer, or the first one when the recording asked only later. */
  get(url: string): Answer | null {
    const exact = this.find((entry) => entry.url === url)
    // Another period of the usage page is close enough, another file or folder is not.
    return exact ?? (/[?&]path=/.test(url) ? null : this.find((entry) => withoutQuery(entry.url) === withoutQuery(url)))
  }

  /** The visitor did something. Only the next recorded step moves the story on. */
  send(method: string, url: string): Answer | null {
    const { entries } = this.recording
    const next = entries.findIndex((entry, index) => index >= this.position && entry.kind === 'send')
    const step = entries[next]
    if (step?.kind === 'send' && step.method === method && step.url === url) {
      this.position = next + 1
      this.play()
      return this.answer(step)
    }

    const earlier = entries.slice(0, this.start).findLast((entry) => entry.kind === 'send' && entry.method === method && entry.url === url)
    return earlier?.kind === 'send' ? this.answer(earlier) : null
  }

  stop() {
    clearTimeout(this.timer)
  }

  private find(matches: (entry: Extract<Entry, { kind: 'get' }>) => boolean): Answer | null {
    const { entries } = this.recording
    // Answers up to the next live event belong to the last one.
    let end = this.position
    while (end < entries.length && entries[end]?.kind === 'get') {
      end++
    }

    const isAnswer = (entry: Entry) => entry.kind === 'get' && matches(entry)
    const found = entries.slice(0, end).findLast(isAnswer) ?? entries.find(isAnswer)
    return found?.kind === 'get' ? this.answer(found) : null
  }

  private play() {
    clearTimeout(this.timer)
    const { entries } = this.recording
    let index = this.position
    while (entries[index]?.kind === 'get') {
      index++
    }

    const next = entries[index]
    if (next?.kind !== 'live') {
      return
    }

    const before = entries[this.position - 1]?.at ?? next.at
    this.timer = setTimeout(() => {
      this.position = index + 1
      this.live(next.target, JSON.parse(this.text(next.body)))
      this.play()
    }, Math.min(LONGEST_PAUSE, Math.max(0, next.at - before)))
  }

  private answer(entry: { status: number; body: number }): Answer {
    return { status: entry.status, body: entry.body < 0 ? '' : this.text(entry.body) }
  }

  /** The JSON with its times moved: the last entry that was played happened now. */
  private text(body: number): string {
    const { at, bodies, entries } = this.recording
    const shift = Date.now() - (entries[Math.max(this.position - 1, this.start)]?.at ?? at)
    return (bodies[body] ?? 'null').replace(/(?<=[:[,])\d{13}(?=[,\]}])/g, (time) => {
      const value = Number(time)
      return Math.abs(value - at) < YEAR ? String(value + shift) : time
    })
  }
}
