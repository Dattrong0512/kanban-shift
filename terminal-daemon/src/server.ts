import { createServer, type Server } from 'node:net'
import { Client, type ClientHost } from './client'
import type { ConsoleHosts } from './consoleHosts'
import { errorCode, type Log } from './log'
import { RequestError } from './protocol'
import { Sessions } from './sessions'
import { readMeta, readOffset, readSessionId, readSize, readStart, type Params } from './startRequest'

const GOODBYE_MS = 1000

export interface ServerOptions {
  token: string
  version: string
  log: Log
  hosts: ConsoleHosts | null
  idleMs: number
  // The daemon has nothing more to do, or it was told to stop.
  onStop(): void
}

export class DaemonServer implements ClientHost {
  readonly token: string
  readonly version: string
  readonly log: Log
  private readonly server: Server
  private readonly sessions: Sessions
  private readonly clients = new Set<Client>()
  private idle: NodeJS.Timeout | null = null
  private stopping: Promise<void> | null = null

  constructor(private readonly options: ServerOptions) {
    this.token = options.token
    this.version = options.version
    this.log = options.log
    this.sessions = new Sessions(options.log, options.hosts, () => this.checkIdle())
    this.server = createServer((socket) => new Client(socket, this))
  }

  listen(endpoint: string): Promise<void> {
    return new Promise((resolve, reject) => {
      this.server.once('error', reject)
      this.server.listen(endpoint, () => {
        this.server.off('error', reject)
        this.server.on('error', (error) => this.log.write('server_error', { code: errorCode(error) }))
        this.checkIdle()
        resolve()
      })
    })
  }

  // Ends every session, then the daemon.
  stop(beforeGoodbye?: () => void): Promise<void> {
    this.stopping ??= this.endEverything()
    return this.stopping.then(async () => {
      beforeGoodbye?.()
      const goodbyes = [...this.clients].map((client) => client.finish())
      await Promise.race([Promise.all(goodbyes), new Promise((resolve) => setTimeout(resolve, GOODBYE_MS))])
      this.options.onStop()
    })
  }

  ready(client: Client): void {
    this.clients.add(client)
    this.checkIdle()
  }

  closed(client: Client): void {
    this.clients.delete(client)
    for (const session of this.sessions.list()) {
      session.unfollow(client)
    }

    this.checkIdle()
  }

  relieved(): void {
    for (const session of this.sessions.list()) {
      session.updateFlow()
    }
  }

  input(sessionId: string, data: Buffer): void {
    this.sessions.find(sessionId)?.write(data)
  }

  async request(client: Client, method: string, params: Params, answer: (result: unknown) => void): Promise<void> {
    switch (method) {
      case 'start':
        answer(this.sessions.start(readStart(params)).info)
        return
      case 'list':
        answer({ sessions: this.sessions.list().map((session) => session.info) })
        return
      case 'attach':
        await this.attach(client, params, answer)
        return
      case 'detach':
        this.sessionOf(params).unfollow(client)
        answer({})
        return
      case 'snapshot':
        answer(await this.sessionOf(params).snapshot())
        return
      case 'resize':
        this.sessionOf(params).resize(readSize(params.cols, 'cols'), readSize(params.rows, 'rows'))
        answer({})
        return
      case 'setMeta':
        this.sessionOf(params).meta = readMeta(params.meta)
        answer({})
        return
      case 'kill':
        await this.sessionOf(params).kill()
        answer({})
        return
      case 'forget':
        this.sessions.forget(readSessionId(params))
        answer({})
        return
      case 'shutdown':
        await this.shutdown(params, answer)
        return
      default:
        throw new RequestError('invalid', 'There is no such method.')
    }
  }

  private sessionOf(params: Params) {
    return this.sessions.get(readSessionId(params))
  }

  private async attach(client: Client, params: Params, answer: (result: unknown) => void): Promise<void> {
    const session = this.sessionOf(params)
    // A client that attaches again starts over, so nothing may arrive from the old place meanwhile.
    session.unfollow(client)
    const attachment = await session.locate(readOffset(params.afterOffset))
    answer({ session: session.info, ...attachment })
    if (this.clients.has(client)) {
      session.follow(client, attachment.startOffset)
    }
  }

  private async shutdown(params: Params, answer: (result: unknown) => void): Promise<void> {
    if (params.force !== true && this.sessions.hasLiving) {
      throw new RequestError('busy', 'A terminal still runs.')
    }

    await this.stop(() => answer({}))
  }

  private async endEverything(): Promise<void> {
    this.log.write('stopping')
    this.server.close()
    await this.sessions.endAll()
  }

  private checkIdle(): void {
    if (this.idle) {
      clearTimeout(this.idle)
      this.idle = null
    }

    if (this.clients.size === 0 && !this.sessions.hasLiving && !this.stopping) {
      this.idle = setTimeout(() => {
        this.log.write('idle')
        void this.stop()
      }, this.options.idleMs)
    }
  }
}
