// Stands in for whisper-cli. It recognizes nothing: the tests choose the answer, and it records what it was given.
import { existsSync, readFileSync, writeFileSync } from 'node:fs'

const [mode, record, ...args] = process.argv.slice(2)
const value = (flag) => args[args.indexOf(flag) + 1]
const audio = readFileSync(value('-f'))

writeFileSync(
  record,
  JSON.stringify({ args, folder: process.cwd(), model: existsSync(value('-m')), header: audio.toString('latin1', 0, 4), bytes: audio.length, secret: process.env.KANBANSHIFT_TEST_SECRET ?? null })
)

switch (mode) {
  case 'text': {
    process.stderr.write('whisper_print_progress_callback: progress =  50%\n')
    // A Vietnamese sentence of the app on two lines. The accents are separate characters, and one of them arrives in two pieces.
    const words = JSON.parse(readFileSync(new URL('../../src/locales/vi.json', import.meta.url), 'utf8'))['problem.timeout.hint'].split(' ')
    const text = Buffer.from(` ${words.slice(0, 4).join(' ')}\n ${words.slice(4).join(' ')}\n`.normalize('NFD'))
    process.stdout.write(text.subarray(0, 4))
    setTimeout(() => process.stdout.write(text.subarray(4)), 50)
    break
  }
  case 'blank':
    process.stdout.write(' [BLANK_AUDIO]\n')
    break
  case 'crash':
    process.stderr.write('a private word\n')
    process.exitCode = 3
    break
  // Another version of the program: it says what is wrong and still ends with 0.
  case 'complains':
    process.stderr.write('usage follows\nerr')
    setTimeout(() => process.stderr.write('or: unknown argument: --no-prints\n'), 50)
    break
  case 'flood':
    process.stdout.write('x'.repeat(4 * 1024 * 1024))
    break
  case 'hang':
    process.stdout.write('too late\n')
    setInterval(() => {}, 1000)
    break
}
