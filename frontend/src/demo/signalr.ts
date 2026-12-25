// Stands in for @microsoft/signalr in the demo: the same connection, fed by the recording.
export enum HubConnectionState {
  Disconnected = 'Disconnected',
  Connected = 'Connected',
}

export enum LogLevel {
  Warning = 3,
}

type Handler = (message: never) => void

const handlers = new Map<string, Set<Handler>>()

export function publish(target: string, message: unknown) {
  handlers.get(target)?.forEach((handler) => {
    handler(message as never)
  })
}

export class HubConnection {
  state = HubConnectionState.Disconnected

  on(target: string, handler: Handler) {
    const all = handlers.get(target) ?? new Set()
    all.add(handler)
    handlers.set(target, all)
  }

  onreconnecting() {}
  onreconnected() {}
  onclose() {}

  start() {
    this.state = HubConnectionState.Connected
    return Promise.resolve()
  }

  stop() {
    this.state = HubConnectionState.Disconnected
    return Promise.resolve()
  }

  invoke() {
    return Promise.resolve()
  }

  send() {
    return Promise.resolve()
  }
}

export class HubConnectionBuilder {
  withUrl() {
    return this
  }

  withAutomaticReconnect() {
    return this
  }

  configureLogging() {
    return this
  }

  build() {
    return new HubConnection()
  }
}
