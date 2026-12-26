// Says "ready", answers each input line, tells its size at "size" and ends at "quit".
import { createInterface } from 'node:readline'
import { WriteStream } from 'node:tty'

// A new stream asks the terminal again; process.stdout keeps the size from its start.
const size = () => (process.stdout.isTTY ? new WriteStream(1).getWindowSize().join('x') : 'none')

console.log(`ready ${size()}`)
createInterface({ input: process.stdin }).on('line', (line) => {
  if (line === 'quit') {
    console.log('bye')
    process.exit(7)
  }

  console.log(line === 'size' ? `size ${size()}` : `got <${line}>`)
})
