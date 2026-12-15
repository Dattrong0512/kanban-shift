import { useEffect, useState } from 'react'
import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr'

type Tick = { seq: number; at: string }

export default function App() {
  const [hub, setHub] = useState('connecting')
  const [tick, setTick] = useState<Tick | null>(null)
  const [echo, setEcho] = useState('')
  const [out, setOut] = useState<Record<string, unknown>>({})

  useEffect(() => {
    const conn = new HubConnectionBuilder().withUrl('/hubs/poc').configureLogging(LogLevel.Warning).withAutomaticReconnect().build()
    conn.on('tick', (t: Tick) => setTick(t))
    conn
      .start()
      .then(async () => {
        setHub(`connected (${conn.connectionId ? 'websockets' : '?'})`)
        setEcho(await conn.invoke<string>('Echo', 'xin chào đăng nhập'))
      })
      .catch((e: Error) => setHub(`error: ${e.message}`))
    return () => void conn.stop()
  }, [])

  const run = async (name: string) => {
    const r = await fetch(`/api/${name}`)
    const body: unknown = r.ok ? await r.json() : `HTTP ${r.status}`
    setOut((o) => ({ ...o, [name]: body }))
  }

  return (
    <main>
      <h1>KanbanShift — PoC-Packaging</h1>
      <p id="hub">SignalR: {hub}</p>
      <p id="tick">tick: {tick ? `${tick.seq} @ ${tick.at}` : '—'}</p>
      <p id="echo">echo: {echo}</p>
      {['info', 'sqlite', 'vec'].map((n) => (
        <button key={n} onClick={() => void run(n)}>
          /api/{n}
        </button>
      ))}
      <pre id="out">{JSON.stringify(out, null, 2)}</pre>
    </main>
  )
}
