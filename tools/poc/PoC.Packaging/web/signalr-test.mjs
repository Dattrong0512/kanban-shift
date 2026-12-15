// Node smoke test for the SignalR hub of the published exe: transport, echo (Vietnamese text), tick ordering.
import { HubConnectionBuilder, HttpTransportType, LogLevel } from '@microsoft/signalr'

const url = process.argv[2] ?? 'http://127.0.0.1:5231/hubs/poc'
const t0 = performance.now()
const conn = new HubConnectionBuilder().withUrl(url, { transport: HttpTransportType.WebSockets, skipNegotiation: false }).configureLogging(LogLevel.Warning).build()
const ticks = []
conn.on('tick', (t) => ticks.push(t.seq))
await conn.start()
const connectMs = performance.now() - t0
const e0 = performance.now()
const echo = await conn.invoke('Echo', 'xin chào — đăng nhập 🚀')
const echoMs = performance.now() - e0
await new Promise((r) => setTimeout(r, 3500))
await conn.stop()
const ordered = ticks.every((s, i) => i === 0 || s === ticks[i - 1] + 1)
console.log(JSON.stringify({ transport: 'WebSockets', connectMs, echo, echoMs, ticks, ordered }))
