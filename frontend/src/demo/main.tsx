// The public demo: the real web app on a recording instead of a server.
import { createRoot } from 'react-dom/client'
import './demo.css'
import { DemoBar } from './DemoBar'
import { Player, type Recording } from './player'
import { publish } from './signalr'
import source from './recording.json?raw'

const recording = JSON.parse(source) as Recording
const player = new Player(recording, publish)
const network = window.fetch.bind(window)

window.fetch = (input, init) => {
  const address = new URL(input instanceof Request ? input.url : input, window.location.href)
  if (!address.pathname.startsWith('/api/')) {
    return network(input, init)
  }

  const url = address.pathname + address.search
  const method = (init?.method ?? 'GET').toUpperCase()
  const answer = method === 'GET' ? player.get(url) : player.send(method, url)
  const { status, body } = answer ?? {
    status: method === 'GET' ? 404 : 409,
    body: JSON.stringify({ error: 'This part is not in the demo. Install KanbanShift to use it.' }),
  }
  return Promise.resolve(new Response(status === 204 ? null : body, { status, headers: { 'Content-Type': 'application/json' } }))
}

createRoot(document.getElementById('demo-bar')!).render(<DemoBar />)
void import('../main')
