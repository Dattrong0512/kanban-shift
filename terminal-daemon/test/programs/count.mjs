// Writes numbered lines. Arguments: how many, how many bytes each, exit code.
const [count, width = '0', code = '0'] = process.argv.slice(2)
let next = 0
function write() {
  while (next < Number(count)) {
    const lines = []
    for (let i = 0; i < 200 && next < Number(count); i++) {
      lines.push(`line ${next++};`.padEnd(Number(width), '.'))
    }

    if (!process.stdout.write(lines.join('\n') + '\n')) {
      process.stdout.once('drain', write)
      return
    }
  }

  process.exitCode = Number(code)
}
write()
