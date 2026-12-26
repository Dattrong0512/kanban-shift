// Leaves a background process in the terminal and ends.
import { spawn } from 'node:child_process'

const child = spawn(process.execPath, ['-e', 'setInterval(() => console.log("tick"), 100)'], { stdio: 'inherit' })
console.log(`orphan=${child.pid};`)
setTimeout(() => process.exit(0), 300)
