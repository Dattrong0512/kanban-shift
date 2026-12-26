// Starts a child that starts another one, and prints the numbers of all three. None of them ends by itself.
import { spawn } from 'node:child_process'

const depth = Number(process.argv[2] ?? 2)
console.log(`pid${depth}=${process.pid};`)
if (depth > 0) {
  spawn(process.execPath, [process.argv[1], String(depth - 1)], { stdio: 'inherit' })
}

setInterval(() => {}, 1000)
