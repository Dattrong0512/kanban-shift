// A client that starts a session, reports it and waits to be ended hard.
import { readState } from '../../src/stateFile'
import { TestClient } from '../daemon'

async function main(): Promise<void> {
  const client = await TestClient.connect(readState(process.argv[2])!)
  const session = await client.startScript('lasting', 'echo.mjs')
  await client.attach('lasting')
  await client.waitForText('lasting', 'ready')
  process.stdout.write(JSON.stringify({ pid: session.pid, offset: client.of('lasting').end }))
}

void main()
