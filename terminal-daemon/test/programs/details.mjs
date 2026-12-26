// Prints how it was started, then ends.
console.log(JSON.stringify({ args: process.argv.slice(2), env: process.env, cwd: process.cwd(), tty: process.stdout.isTTY === true }))
