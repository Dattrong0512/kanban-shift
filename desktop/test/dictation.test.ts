// Dictation without a microphone, a real model or a real recognizer. dictation.live.ts uses real ones.
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { delimiter, join } from 'node:path'
import { test, type TestContext } from 'node:test'
import { setTimeout as delay } from 'node:timers/promises'
import type { DictationProgress } from '../src/contract'
import { Dictation, dictationHelp, type DictationOptions } from '../src/dictation'
import { MODEL_SOURCE } from '../src/modelDownload'
import { translate } from '../src/text'
import { findEngine } from '../src/whisper'

const PROGRAM = process.platform === 'win32' ? 'whisper-cli.exe' : 'whisper-cli'
const MULTILINGUAL = 51_865

function temporary(t: TestContext): string {
  const folder = mkdtempSync(join(tmpdir(), 'ks-dictation-'))
  t.after(() => rmSync(folder, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 }))
  return folder
}

// The start of a real model file, and then nothing that a recognizer could use.
function modelBytes(words = MULTILINGUAL, size = 300_000): Buffer {
  const bytes = Buffer.alloc(size, 7)
  bytes.writeUInt32LE(0x67676d6c, 0)
  bytes.writeInt32LE(words, 4)
  return bytes
}

const sha256 = (bytes: Buffer) => createHash('sha256').update(bytes).digest('hex')

function setup(t: TestContext, options: Partial<DictationOptions> = {}, bytes = modelBytes()) {
  const base = temporary(t)
  const file = join(base, 'download.bin')
  writeFileSync(file, bytes)
  const folder = join(base, 'dictation')
  const progress: DictationProgress[] = []
  const dictation = new Dictation({ folder, findEngine: async () => null, pickModel: async () => file, onProgress: (each) => progress.push(each), ...options })
  return { dictation, folder, file, progress, checksum: sha256(bytes) }
}

test('the recognizer is a program on the PATH, never one of the current folder', async (t) => {
  const folder = temporary(t)
  const program = join(folder, PROGRAM)
  assert.equal(await findEngine({ PATH: folder }, []), null)
  writeFileSync(program, '')
  chmodSync(program, 0o755)
  const found = { file: program, args: [] }
  assert.deepEqual(await findEngine({ PATH: ['', '.', join(folder, 'nothing'), folder].join(delimiter) }, []), found)
  assert.equal(await findEngine({ PATH: ['', '.', 'relative'].join(delimiter) }, []), null)
  assert.equal(await findEngine({}, []), null)
  // An app of the Dock does not get the PATH of the shell.
  assert.deepEqual(await findEngine({ PATH: '' }, [folder]), found)
  mkdirSync(join(folder, 'other', PROGRAM), { recursive: true })
  assert.equal(await findEngine({ PATH: join(folder, 'other') }, []), null, 'a folder is not a program')
})

test('without a recognizer and a model the status says so', async (t) => {
  const { dictation } = setup(t)
  assert.deepEqual(await dictation.status(), { engine: 'missing', model: 'missing' })
  assert.deepEqual(await setup(t, { findEngine: async () => ({ file: '/bin/whisper-cli', args: [] }) }).dictation.status(), { engine: 'ready', model: 'missing' })
})

test('the user gets one next step at a time, in their language', () => {
  const missing = { engine: 'missing', model: 'missing' } as const
  assert.match(dictationHelp(missing, 'win32', 'en')!, /whisper-cli\.exe.*PATH.*start KanbanShift again/)
  assert.match(dictationHelp(missing, 'darwin', 'en')!, /brew install whisper-cpp/)
  assert.match(dictationHelp({ engine: 'ready', model: 'missing' }, 'win32', 'en')!, /SHA-256/)
  // What the user agrees to: how much, and from where.
  for (const language of ['en', 'vi'] as const) {
    assert.match(dictationHelp({ engine: 'ready', model: 'missing' }, 'win32', language)!, /148 MB.*Hugging Face/)
  }
  assert.notEqual(dictationHelp(missing, 'win32', 'vi'), dictationHelp(missing, 'win32', 'en'))
  assert.equal(dictationHelp({ engine: 'ready', model: 'ready' }, 'win32', 'en'), null)
})

test('a model with the right checksum is copied, with progress', async (t) => {
  const { dictation, folder, file, progress, checksum } = setup(t)
  // Web pages show it in both ways, and copying often adds a space.
  assert.deepEqual(await dictation.importModel(` ${checksum.toUpperCase()}\n`), { state: 'ready' })
  assert.equal((await dictation.status()).model, 'ready')
  assert.deepEqual(readdirSync(folder), [`model-${checksum}.bin`])
  assert.ok(existsSync(file), 'the file of the user stays')
  assert.deepEqual(progress.at(-1), { task: 'import', percent: 100 })
  assert.ok(progress.every((each, index) => index === 0 || each.percent > progress[index - 1].percent))
})

test('a wrong file leaves nothing behind, and the user can try again', async (t) => {
  const { dictation, folder, checksum } = setup(t)
  assert.deepEqual(await dictation.importModel('0'.repeat(64)), { state: 'failed', reason: 'checksum' })
  assert.deepEqual(readdirSync(folder), [])
  assert.equal((await dictation.status()).model, 'missing')
  assert.deepEqual(await dictation.importModel(checksum), { state: 'ready' })
})

test('without a complete checksum no file is asked for', async (t) => {
  let asked = 0
  const { dictation } = setup(t, { pickModel: async () => (asked++, null) })
  for (const value of [undefined, 5, '', 'abc', 'g'.repeat(64), '0'.repeat(65), ['0'.repeat(64)]]) {
    assert.deepEqual(await dictation.importModel(value), { state: 'failed', reason: 'checksum' })
  }

  assert.equal(asked, 0)
})

test('only a model that knows Vietnamese is taken', async (t) => {
  const cases: [string, Buffer, string][] = [
    ['another file', Buffer.alloc(300_000, 1), 'format'],
    ['an empty file', Buffer.alloc(0), 'format'],
    ['a model for English only', modelBytes(MULTILINGUAL - 1), 'language']
  ]
  for (const [what, bytes, reason] of cases) {
    const { dictation, folder, checksum } = setup(t, {}, bytes)
    assert.deepEqual(await dictation.importModel(checksum), { state: 'failed', reason }, what)
    assert.equal(existsSync(join(folder, `model-${checksum}.bin`)), false, what)
  }
})

test('a full disk is noticed before the copy, and a file that is gone too', async (t) => {
  const full = setup(t, { freeBytes: async () => 1000 })
  assert.deepEqual(await full.dictation.importModel(full.checksum), { state: 'failed', reason: 'space' })
  assert.deepEqual(readdirSync(full.folder), [])

  const gone = setup(t, { pickModel: async () => join(tmpdir(), 'ks-no-such-model.bin') })
  assert.deepEqual(await gone.dictation.importModel(gone.checksum), { state: 'failed', reason: 'file' })
})

test('a new model takes the place of the old one, and a failed one does not', async (t) => {
  const first = modelBytes()
  const second = modelBytes(MULTILINGUAL + 1)
  const { dictation, folder, file } = setup(t, {}, first)
  await dictation.importModel(sha256(first))
  writeFileSync(file, second)
  assert.deepEqual(await dictation.importModel(sha256(first)), { state: 'failed', reason: 'checksum' })
  assert.deepEqual(readdirSync(folder), [`model-${sha256(first)}.bin`])
  assert.deepEqual(await dictation.importModel(sha256(second)), { state: 'ready' })
  assert.deepEqual(readdirSync(folder), [`model-${sha256(second)}.bin`])
})

test('the user can close the file dialog or cancel the copy', async (t) => {
  const closed = setup(t, { pickModel: async () => null })
  assert.deepEqual(await closed.dictation.importModel(closed.checksum), { state: 'canceled' })

  const large = modelBytes(MULTILINGUAL, 24 * 1024 * 1024)
  const canceled = setup(t, { onProgress: () => canceled.dictation.cancel() }, large)
  assert.deepEqual(await canceled.dictation.importModel(canceled.checksum), { state: 'canceled' })
  assert.deepEqual(readdirSync(canceled.folder), [])
})

// One second of a tone, as the page sends it: 16 kHz, one channel, 16 bits.
function sound(seconds = 1, loudness = 8000): ArrayBuffer {
  return Int16Array.from({ length: seconds * 16_000 }, (_, index) => Math.sin(index / 6) * loudness).buffer
}

async function ready(t: TestContext, mode: string, options: Partial<DictationOptions> = {}) {
  const base = temporary(t)
  const record = join(base, 'seen.json')
  const engine = { file: process.execPath, args: [join(import.meta.dirname, 'programs', 'whisper.mjs'), mode, record] }
  const made = setup(t, { findEngine: async () => engine, ...options })
  assert.deepEqual(await made.dictation.importModel(made.checksum), { state: 'ready' })
  made.progress.length = 0
  return { ...made, record, model: `model-${made.checksum}.bin` }
}

const started = async (record: string) => {
  for (const deadline = Date.now() + 15_000; !existsSync(record); ) {
    assert.ok(Date.now() < deadline, 'the recognizer did not start')
    await delay(10)
  }
}

test('speech becomes Vietnamese text with whole characters, and the sound is gone afterwards', async (t) => {
  process.env.KANBANSHIFT_TEST_SECRET = 'secret'
  t.after(() => delete process.env.KANBANSHIFT_TEST_SECRET)
  const { dictation, folder, record, progress, model } = await ready(t, 'text')
  assert.deepEqual(await dictation.transcribe(sound(), 'vi'), { state: 'done', text: translate('vi', 'problem.timeout.hint') })
  assert.deepEqual(progress, [{ task: 'transcribe', percent: 50 }])
  assert.deepEqual(readdirSync(folder), [model])

  const seen = JSON.parse(readFileSync(record, 'utf8'))
  assert.equal(realpathSync(seen.folder), realpathSync(folder))
  assert.equal(seen.args[seen.args.indexOf('-m') + 1], model, 'a relative name, because a program may not read the letters of a user name')
  assert.equal(seen.args[seen.args.indexOf('-l') + 1], 'vi')
  assert.equal(seen.model, true)
  assert.equal(seen.header, 'RIFF')
  assert.equal(seen.bytes, 44 + 32_000)
  assert.equal(seen.secret, null, 'the environment of the app stays here')
})

test('the sound is checked again, and nothing starts for a wrong one', async (t) => {
  const { dictation, record } = await ready(t, 'text')
  const wrong: [string, unknown, unknown][] = [
    ['no sound', undefined, 'vi'],
    ['a path', 'C:\\sound.wav', 'vi'],
    ['half a sample', new ArrayBuffer(32_001), 'vi'],
    ['more than two minutes', new ArrayBuffer(120 * 32_000 + 2), 'vi'],
    ['another language', sound(), 'vi --output-file x'],
    ['no language', sound(), undefined]
  ]
  for (const [what, audio, language] of wrong) {
    assert.deepEqual(await dictation.transcribe(audio, language), { state: 'failed', reason: 'audio' }, what)
  }

  // A recognizer invents sentences for silence.
  assert.deepEqual(await dictation.transcribe(sound(1, 0), 'vi'), { state: 'empty' })
  assert.deepEqual(await dictation.transcribe(new ArrayBuffer(0), 'vi'), { state: 'empty' })
  assert.equal(existsSync(record), false)
})

test('noise without words is empty', async (t) => {
  assert.deepEqual(await (await ready(t, 'blank')).dictation.transcribe(sound(), 'vi'), { state: 'empty' })
})

test('without a recognizer or a model nothing is recognized', async (t) => {
  const noEngine = await ready(t, 'text', { findEngine: async () => null })
  assert.deepEqual(await noEngine.dictation.transcribe(sound(), 'vi'), { state: 'failed', reason: 'setup' })
  const noModel = setup(t, { findEngine: async () => ({ file: process.execPath, args: [] }) })
  assert.deepEqual(await noModel.dictation.transcribe(sound(), 'vi'), { state: 'failed', reason: 'setup' })
})

test('a model that changed on the disk is never loaded', async (t) => {
  const { dictation, folder, model, record } = await ready(t, 'text')
  const bytes = modelBytes()
  bytes[1000] ^= 1
  writeFileSync(join(folder, model), bytes)
  assert.deepEqual(await dictation.transcribe(sound(), 'vi'), { state: 'failed', reason: 'setup' })
  assert.equal(existsSync(record), false)
  assert.equal((await dictation.status()).model, 'missing')
})

test('a recognizer that fails, floods or hangs gives a clear problem and leaves nothing', async (t) => {
  const cases: [string, Partial<DictationOptions>][] = [
    ['crash', {}],
    ['complains', {}],
    ['flood', {}],
    ['hang', { limitMs: 700 }]
  ]
  for (const [mode, options] of cases) {
    const { dictation, folder, model } = await ready(t, mode, options)
    assert.deepEqual(await dictation.transcribe(sound(), 'vi'), { state: 'failed', reason: 'engine' }, mode)
    assert.deepEqual(readdirSync(folder), [model], mode)
  }

  const broken = await ready(t, 'text', { findEngine: async () => ({ file: join(tmpdir(), 'ks-no-such-program'), args: [] }) })
  assert.deepEqual(await broken.dictation.transcribe(sound(), 'vi'), { state: 'failed', reason: 'engine' })
  assert.deepEqual(readdirSync(broken.folder), [broken.model])
})

test('cancel ends the recognizer, drops its text and frees the next start', async (t) => {
  const { dictation, folder, record, model } = await ready(t, 'hang')
  const result = dictation.transcribe(sound(), 'vi')
  assert.deepEqual(await dictation.transcribe(sound(), 'vi'), { state: 'failed', reason: 'busy' })
  await started(record)
  assert.equal(dictation.active, true)
  // Also what the app does before it quits: it waits until the sound is gone.
  await dictation.close()
  assert.equal(dictation.active, false)
  assert.deepEqual(readdirSync(folder), [model])
  assert.deepEqual(await result, { state: 'canceled' })
})

test('what a crash left behind is removed at the next start, and the model stays', async (t) => {
  const { dictation, folder, model } = await ready(t, 'text')
  mkdirSync(join(folder, 'work-abc123'))
  writeFileSync(join(folder, 'work-abc123', 'audio.wav'), 'sound')
  writeFileSync(join(folder, 'import-1234.tmp'), 'half a model')
  writeFileSync(join(folder, 'notes.txt'), 'not ours')
  await dictation.removeLeftovers()
  assert.deepEqual(readdirSync(folder).sort(), [model, 'notes.txt'])
  // Without the folder there is nothing to do.
  await setup(t).dictation.removeLeftovers()
})

type Answer = (init: RequestInit) => Response | Promise<Response>

// Takes the place of the network. Each request gets the next answer, and one without an answer fails like a computer that is offline.
function network(t: TestContext, ...answers: Answer[]) {
  const requests: { url: string; init: RequestInit }[] = []
  t.mock.method(globalThis, 'fetch', async (url: string | URL, init: RequestInit = {}) => {
    const answer = answers[requests.length]
    requests.push({ url: String(url), init })
    if (!answer) {
      throw new TypeError('fetch failed')
    }

    return answer(init)
  })
  return requests
}

const PAGE = 'https://huggingface.co/a/model.bin'
const CDN = 'https://cdn.example.hf.co/model.bin?signature=1'
const NETWORK = { state: 'failed', reason: 'network' }
const moved = (location: string): Answer => () => new Response(null, { status: 302, headers: { location } })
const sends = (bytes: Buffer, headers: Record<string, string> = { 'content-length': String(bytes.length) }): Answer => () => new Response(new Uint8Array(bytes), { headers })

function setupDownload(t: TestContext, options: Partial<DictationOptions> = {}) {
  const bytes = modelBytes()
  return { ...setup(t, { source: { url: PAGE, bytes: bytes.length, sha256: sha256(bytes) }, ...options }), bytes }
}

test('the download is one fixed version of a multilingual model, asked for without an account', async (t) => {
  const { dictation, folder } = setup(t)
  const requests = network(t, sends(modelBytes()))
  assert.deepEqual(await dictation.downloadModel(), NETWORK, 'a file of another size')
  assert.deepEqual(readdirSync(folder), [])
  assert.equal(requests.length, 1)
  const [{ url, init }] = requests
  assert.equal(url, 'https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.bin')
  assert.equal(init.redirect, 'manual')
  assert.equal(init.credentials, 'omit')
  assert.deepEqual([...new Headers(init.headers)], [['accept-encoding', 'identity']])
  assert.deepEqual(MODEL_SOURCE, { url, bytes: 147_951_465, sha256: '60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe' })
})

test('a download follows the publisher to its file servers, with progress, and is ready to use', async (t) => {
  const { dictation, folder, progress, checksum, bytes } = setupDownload(t)
  const requests = network(t, moved('/b/model.bin'), moved(CDN), sends(bytes))
  assert.deepEqual(await dictation.downloadModel(), { state: 'ready' })
  assert.deepEqual(requests.map((request) => request.url), [PAGE, 'https://huggingface.co/b/model.bin', CDN])
  assert.equal((await dictation.status()).model, 'ready')
  assert.deepEqual(readdirSync(folder), [`model-${checksum}.bin`])
  assert.deepEqual(readFileSync(join(folder, `model-${checksum}.bin`)), bytes)
  assert.deepEqual(progress.at(-1), { task: 'download', percent: 100 })
})

test('a download never leaves the encrypted servers of the publisher', async (t) => {
  const places = [
    'http://cdn.example.hf.co/model.bin',
    'https://example.com/model.bin',
    'https://evil-hf.co/model.bin',
    'https://huggingface.co.example.com/model.bin',
    'https://user:password@huggingface.co/model.bin',
    'https://huggingface.co:8443/model.bin',
    'file:///C:/model.bin',
    'https://'
  ]
  for (const place of places) {
    const { dictation, folder, bytes } = setupDownload(t)
    const requests = network(t, moved(place), sends(bytes))
    assert.deepEqual(await dictation.downloadModel(), NETWORK, place)
    assert.equal(requests.length, 1, place)
    assert.deepEqual(readdirSync(folder), [], place)
  }

  const circle = setupDownload(t)
  const requests = network(t, ...Array.from({ length: 50 }, () => moved(PAGE)))
  assert.deepEqual(await circle.dictation.downloadModel(), NETWORK)
  assert.ok(requests.length <= 6)
})

test('a download refuses an initial address outside the encrypted servers of the publisher', async (t) => {
  const bytes = modelBytes()
  const bad = setup(t, { source: { url: 'http://huggingface.co/a/model.bin', bytes: bytes.length, sha256: sha256(bytes) } })
  const requests = network(t, sends(bytes))
  assert.deepEqual(await bad.dictation.downloadModel(), NETWORK)
  assert.equal(requests.length, 0)
  assert.deepEqual(readdirSync(bad.folder), [])
})

test('a downloaded model can transcribe speech right away', async (t) => {
  const bytes = modelBytes()
  const record = join(temporary(t), 'seen.json')
  const engine = { file: process.execPath, args: [join(import.meta.dirname, 'programs', 'whisper.mjs'), 'text', record] }
  const { dictation, folder, progress } = setup(t, {
    findEngine: async () => engine,
    source: { url: PAGE, bytes: bytes.length, sha256: sha256(bytes) }
  })
  network(t, sends(bytes))
  assert.deepEqual(await dictation.downloadModel(), { state: 'ready' })
  assert.deepEqual(progress.at(-1), { task: 'download', percent: 100 })
  assert.deepEqual(await dictation.transcribe(sound(), 'vi'), { state: 'done', text: translate('vi', 'problem.timeout.hint') })
  assert.deepEqual(readdirSync(folder), [`model-${sha256(bytes)}.bin`])
})

test('a bad answer leaves nothing behind, and the user can try again', async (t) => {
  const { dictation, folder, bytes } = setupDownload(t)
  const changed = Buffer.from(bytes)
  changed[1000] ^= 1
  const cases: [string, Answer, string][] = [
    ['an error page', () => new Response('gone', { status: 404 }), 'network'],
    ['a redirect to nowhere', () => new Response(null, { status: 302 }), 'network'],
    ['no content', () => new Response(null), 'network'],
    ['another length', sends(bytes, { 'content-length': String(bytes.length + 1) }), 'network'],
    ['a part of the file', sends(bytes.subarray(0, 1000), {}), 'network'],
    ['a connection that breaks', () => new Response(new ReadableStream({ pull: (controller) => controller.error(new TypeError('terminated')) })), 'network'],
    ['another file of the same size', sends(changed), 'checksum']
  ]
  for (const [what, answer, reason] of cases) {
    network(t, answer)
    assert.deepEqual(await dictation.downloadModel(), { state: 'failed', reason }, what)
    assert.deepEqual(readdirSync(folder), [], what)
  }

  network(t)
  assert.deepEqual(await dictation.downloadModel(), NETWORK, 'offline')
  network(t, sends(bytes, {}))
  assert.deepEqual(await dictation.downloadModel(), { state: 'ready' })
})

test('a server that sends more than the model is cut off', async (t) => {
  const { dictation, folder, bytes } = setupDownload(t)
  let sent = 0
  const endless = new ReadableStream({
    pull(controller) {
      sent += 65_536
      controller.enqueue(new Uint8Array(65_536))
    }
  })
  network(t, () => new Response(endless))
  assert.deepEqual(await dictation.downloadModel(), NETWORK)
  assert.ok(sent < bytes.length + 10 * 65_536, String(sent))
  assert.deepEqual(readdirSync(folder), [])
})

test('a full disk is noticed before anything is asked for', async (t) => {
  const { dictation } = setupDownload(t, { freeBytes: async () => 1000 })
  const requests = network(t)
  assert.deepEqual(await dictation.downloadModel(), { state: 'failed', reason: 'space' })
  assert.equal(requests.length, 0)
})

test('the user can cancel a download at any moment, and it stops the connection', async (t) => {
  const waiting = setupDownload(t)
  const requests = network(t, ({ signal }) => new Promise((_, reject) => signal!.addEventListener('abort', () => reject(signal!.reason))))
  const result = waiting.dictation.downloadModel()
  assert.deepEqual(await waiting.dictation.downloadModel(), { state: 'failed', reason: 'busy' })
  while (requests.length === 0) {
    await delay(5)
  }

  await waiting.dictation.close()
  assert.deepEqual(await result, { state: 'canceled' })

  const loading = setupDownload(t, { onProgress: () => loading.dictation.cancel() })
  let stopped = false
  const slow = new ReadableStream({
    async pull(controller) {
      await delay(5)
      controller.enqueue(new Uint8Array(10_000))
    },
    cancel: () => void (stopped = true)
  })
  network(t, () => new Response(slow))
  assert.deepEqual(await loading.dictation.downloadModel(), { state: 'canceled' })
  assert.equal(stopped, true)
  assert.deepEqual(readdirSync(loading.folder), [])
})

test('a download takes the place of an imported model only when it is complete', async (t) => {
  const { dictation, folder, file, checksum, bytes } = setupDownload(t)
  const own = modelBytes(MULTILINGUAL + 1)
  writeFileSync(file, own)
  assert.deepEqual(await dictation.importModel(sha256(own)), { state: 'ready' })
  network(t, sends(bytes.subarray(0, 1000), {}))
  assert.deepEqual(await dictation.downloadModel(), NETWORK)
  assert.deepEqual(readdirSync(folder), [`model-${sha256(own)}.bin`])
  network(t, sends(bytes))
  assert.deepEqual(await dictation.downloadModel(), { state: 'ready' })
  assert.deepEqual(readdirSync(folder), [`model-${checksum}.bin`])
})

test('nothing but the download uses the network', async (t) => {
  const requests = network(t)
  const missing = setup(t, { findEngine: async () => ({ file: process.execPath, args: [] }) })
  await missing.dictation.removeLeftovers()
  await missing.dictation.status()
  await missing.dictation.transcribe(sound(), 'vi')
  const { dictation } = await ready(t, 'text')
  await dictation.transcribe(sound(), 'vi')
  assert.equal(requests.length, 0)
})

test('one thing runs at a time', async (t) => {
  let answer: (file: string | null) => void = () => {}
  const { dictation, checksum } = setup(t, { pickModel: () => new Promise((resolve) => (answer = resolve)) })
  const first = dictation.importModel(checksum)
  assert.deepEqual(await dictation.importModel(checksum), { state: 'failed', reason: 'busy' })
  answer(null)
  assert.deepEqual(await first, { state: 'canceled' })
})
