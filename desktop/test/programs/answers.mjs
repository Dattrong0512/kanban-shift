// Plays the backend program for one question. The first argument is the behaviour.
const [mode, ...args] = process.argv.slice(2)
const say = (answer) => console.log(JSON.stringify({ ok: true, url: 'http://127.0.0.1:1/', version: '1.0.0', pid: 1, ...answer }))
const stay = () => setTimeout(() => {}, 5_000)

const modes = {
  arguments: () => say({ url: `http://127.0.0.1:1/?${encodeURIComponent(JSON.stringify(args))}` }),
  stop: () => say({ stopped: false, busy: args }),
  stays: () => {
    say({ pid: 7 })
    stay()
  },
  noise: () => {
    process.stdout.write('a warning\n{"not":"it"}\n{"ok":true,"url":"http://127.')
    setTimeout(() => process.stdout.write('0.0.1:1/","version":"1","pid":8}\n'), 50)
  },
  crash: () => process.exit(9),
  hang: stay
}
modes[mode]()
