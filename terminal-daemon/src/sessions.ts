import type { ConsoleHosts } from './consoleHosts'
import type { Log } from './log'
import { errorCode } from './log'
import { RequestError } from './protocol'
import { Session, type SessionSpec } from './session'

const KEEP_ENDED_MS = 60 * 60 * 1000

// All sessions of this daemon, living and ended.
export class Sessions {
  private readonly all = new Map<string, Session>()
  private closing = false

  constructor(
    private readonly log: Log,
    private readonly hosts: ConsoleHosts | null,
    private readonly onChange: () => void
  ) {}

  get hasLiving(): boolean {
    return this.living().length > 0
  }

  list(): Session[] {
    return [...this.all.values()]
  }

  get(sessionId: string): Session {
    const session = this.all.get(sessionId)
    if (!session) {
      throw new RequestError('not_found', 'There is no such session.')
    }

    return session
  }

  find(sessionId: string): Session | undefined {
    return this.all.get(sessionId)
  }

  start(spec: SessionSpec): Session {
    if (this.closing) {
      throw new RequestError('busy', 'The terminal service stops.')
    }

    if (this.all.has(spec.sessionId)) {
      throw new RequestError('exists', 'This session exists already.')
    }

    if (spec.owner !== null && (this.all.get(spec.owner)?.exited ?? true)) {
      throw new RequestError('not_found', 'The owner does not run.')
    }

    const session = this.create(spec)
    this.all.set(session.id, session)
    this.log.write('session_started', { sessionId: session.id, kind: spec.kind, pid: session.info.pid })
    this.onChange()
    return session
  }

  forget(sessionId: string): void {
    const session = this.get(sessionId)
    if (!session.exited) {
      throw new RequestError('busy', 'This session still runs.')
    }

    this.remove(session)
  }

  // After this no session can start any more.
  async endAll(): Promise<void> {
    this.closing = true
    await Promise.allSettled(this.living().map((session) => session.kill()))
  }

  private create(spec: SessionSpec): Session {
    try {
      return new Session(spec, this.hosts, (session) => this.ended(session))
    } catch (error) {
      this.log.write('start_failed', { sessionId: spec.sessionId, code: errorCode(error) })
      throw new RequestError('start_failed', 'The program could not start.')
    }
  }

  private ended(session: Session): void {
    this.log.write('session_ended', { sessionId: session.id, exitCode: session.info.exitCode })
    for (const companion of this.living().filter((other) => other.owner === session.id)) {
      companion.kill().catch((error: unknown) => {
        this.log.write('kill_failed', { sessionId: companion.id, code: errorCode(error) })
      })
    }

    setTimeout(() => this.remove(session), KEEP_ENDED_MS).unref()
    this.onChange()
  }

  private remove(session: Session): void {
    if (this.all.get(session.id) === session) {
      this.all.delete(session.id)
      session.dispose()
    }
  }

  private living(): Session[] {
    return this.list().filter((session) => !session.exited)
  }
}
