// Speech to text on this computer. Only downloadModel uses the network, and it sends nothing of the user. Nothing writes a log.
import { createHash, randomBytes } from 'node:crypto'
import { createReadStream } from 'node:fs'
import { mkdir, mkdtemp, open, readdir, rm, stat, statfs, writeFile, type FileHandle } from 'node:fs/promises'
import { basename, join } from 'node:path'
import { pipeline } from 'node:stream/promises'
import type { BackendCommand } from './backend'
import { DICTATION_MAX_SECONDS, DICTATION_SAMPLE_RATE, type DictationProgress, type DictationResult, type DictationSetup, type DictationStatus, type Language } from './contract'
import { isLanguage } from './language'
import { download, DownloadError, MODEL_SOURCE, type ModelSource } from './modelDownload'
import { renameWithPatience } from './runtimeFiles'
import { translate } from './text'
import { checkModel, recognize, type Recognition } from './whisper'

const CHECKSUM = /^[0-9a-f]{64}$/
// The name holds the checksum, so a model and what it must be never get apart.
const MODEL_NAME = /^model-([0-9a-f]{64})\.bin$/
const LEFTOVER_COPY = /^import-[0-9a-f]+\.tmp$/
const WORK_PREFIX = 'work-'
const SOUND_FILE = 'audio.wav'
const CHUNK_BYTES = 1024 * 1024
const MAX_AUDIO_BYTES = DICTATION_MAX_SECONDS * DICTATION_SAMPLE_RATE * 2
// Less than a tenth of a second, or nothing louder than the noise of a muted microphone.
const MIN_SAMPLES = DICTATION_SAMPLE_RATE / 10
const MIN_LOUDNESS = 50
// A slow computer needs longer than the speech itself.
const LIMIT_MS = 5 * 60_000
// The disk must not be full after the copy.
const SPARE_BYTES = 200 * 1024 * 1024
// A security program often looks into a new file for a moment.
const REMOVE = { recursive: true, force: true, maxRetries: 20, retryDelay: 100 } as const

type SetupProblem = Extract<DictationSetup, { state: 'failed' }>['reason']

export interface DictationOptions {
  // Only for dictation. It is made on first use.
  folder: string
  findEngine(): Promise<BackendCommand | null>
  // Asks the user for a file. Null when they close the dialog.
  pickModel(): Promise<string | null>
  onProgress(progress: DictationProgress): void
  // For tests. The app always uses the one in modelDownload.ts.
  source?: ModelSource
  freeBytes?(folder: string): Promise<number>
  limitMs?: number
}

export class Dictation {
  private job: AbortController | null = null
  private running: Promise<unknown> = Promise.resolve()
  private checked = ''

  constructor(private readonly options: DictationOptions) {}

  async status(): Promise<DictationStatus> {
    const [engine, model] = await Promise.all([this.options.findEngine(), this.findModel()])
    return { engine: engine ? 'ready' : 'missing', model: model ? 'ready' : 'missing' }
  }

  // The checksum comes from the page where the user got the model. Without it nothing proves that the file is complete and genuine.
  async importModel(checksum: unknown): Promise<DictationSetup> {
    const expected = typeof checksum === 'string' ? checksum.trim().toLowerCase() : ''
    if (!CHECKSUM.test(expected)) {
      return failed('checksum')
    }

    return this.run(failed('busy'), async (signal) => {
      const source = await this.options.pickModel()
      return source === null || signal.aborted ? { state: 'canceled' } : this.copyModel(source, expected, signal)
    })
  }

  // The user asked for it, and only for this one file: the page cannot name another.
  async downloadModel(): Promise<DictationSetup> {
    const source = this.options.source ?? MODEL_SOURCE
    return this.run(failed('busy'), (signal) => this.storeModel('download', download(source, signal), source.bytes, source.sha256, signal))
  }

  // `audio` holds 16-bit samples of one channel at 16 kHz.
  async transcribe(audio: unknown, language: unknown): Promise<DictationResult> {
    if (!(audio instanceof ArrayBuffer) || audio.byteLength % 2 !== 0 || audio.byteLength > MAX_AUDIO_BYTES || !isLanguage(language)) {
      return { state: 'failed', reason: 'audio' }
    }

    if (isSilent(new Int16Array(audio))) {
      return { state: 'empty' }
    }

    return this.run<DictationResult>({ state: 'failed', reason: 'busy' }, async (signal) => {
      const [engine, model] = await Promise.all([this.options.findEngine(), this.checkedModel()])
      if (signal.aborted) {
        return { state: 'canceled' }
      }

      if (!engine || !model) {
        return { state: 'failed', reason: 'setup' }
      }

      try {
        const text = await this.recognizeSound(audio, { engine, model, language, signal })
        // A cancel that comes together with the last word still counts.
        return signal.aborted ? { state: 'canceled' } : text === '' ? { state: 'empty' } : { state: 'done', text }
      } catch {
        return signal.aborted ? { state: 'canceled' } : { state: 'failed', reason: 'engine' }
      }
    })
  }

  get active(): boolean {
    return this.job !== null
  }

  cancel(): void {
    this.job?.abort()
  }

  // Resolves when the recognizer ended and the sound is gone from the disk.
  async close(): Promise<void> {
    this.cancel()
    await this.running
  }

  // The app can crash while a recognizer works. Only one app uses the folder, so nothing in it is in use at the start.
  async removeLeftovers(): Promise<void> {
    for (const name of await readdir(this.options.folder).catch(() => [])) {
      if (name.startsWith(WORK_PREFIX) || LEFTOVER_COPY.test(name)) {
        await rm(join(this.options.folder, name), REMOVE).catch(() => {})
      }
    }
  }

  private async run<T>(busy: T, work: (signal: AbortSignal) => Promise<T>): Promise<T> {
    if (this.job) {
      return busy
    }

    const job = new AbortController()
    this.job = job
    const working = work(job.signal).finally(() => {
      this.job = null
    })
    this.running = working.catch(() => {})
    return working
  }

  private async recognizeSound(audio: ArrayBuffer, options: Pick<Recognition, 'engine' | 'model' | 'language' | 'signal'>): Promise<string> {
    const { folder, limitMs = LIMIT_MS } = this.options
    // Only this user can open a folder of mkdtemp on macOS. On Windows the folder of the app already belongs to the user.
    const work = await mkdtemp(join(folder, WORK_PREFIX))
    try {
      await writeFile(join(work, SOUND_FILE), waveFile(audio), { mode: 0o600 })
      return await recognize({ ...options, folder, limitMs, audio: join(basename(work), SOUND_FILE), onProgress: this.reporter('transcribe') })
    } finally {
      await rm(work, REMOVE).catch(() => {})
    }
  }

  // Null when there is none, or when it is not what the user installed. It is read again only after it changed.
  private async checkedModel(): Promise<string | null> {
    const name = await this.findModel()
    if (name === null) {
      return null
    }

    const file = join(this.options.folder, name)
    try {
      const { size, mtimeMs } = await stat(file)
      const seen = `${name} ${size} ${mtimeMs}`
      if (this.checked !== seen) {
        const hash = createHash('sha256')
        await pipeline(createReadStream(file, { highWaterMark: CHUNK_BYTES }), hash)
        if (hash.digest('hex') !== MODEL_NAME.exec(name)![1]) {
          await rm(file, REMOVE)
          return null
        }

        this.checked = seen
      }

      return name
    } catch {
      return null
    }
  }

  private async copyModel(source: string, expected: string, signal: AbortSignal): Promise<DictationSetup> {
    try {
      const { size } = await stat(source)
      const kind = await checkModel(source)
      return kind === 'ok' ? await this.storeModel('import', createReadStream(source, { highWaterMark: CHUNK_BYTES }), size, expected, signal) : failed(kind)
    } catch {
      return signal.aborted ? { state: 'canceled' } : failed('file')
    }
  }

  // Nothing is read from `content` before the disk has room. The temporary file is created only after the first bytes arrive,
  // and it gets its name only after its checksum was right.
  private async storeModel(task: 'import' | 'download', content: AsyncIterable<Uint8Array>, size: number, expected: string, signal: AbortSignal): Promise<DictationSetup> {
    const { folder } = this.options
    const temporary = join(folder, `import-${randomBytes(4).toString('hex')}.tmp`)
    let handle: FileHandle | null = null
    try {
      await mkdir(folder, { recursive: true })
      if ((await (this.options.freeBytes ?? freeBytes)(folder)) < size + SPARE_BYTES) {
        return failed('space')
      }

      const chunks = content[Symbol.asyncIterator]()
      const first = await chunks.next()
      if (signal.aborted) {
        await chunks.return?.()
        return { state: 'canceled' }
      }

      if (first.done) {
        return failed('checksum')
      }

      // Awaiting open prevents a rejected source from racing with cleanup and leaving an empty file behind.
      handle = await open(temporary, 'wx')
      if (signal.aborted) {
        await chunks.return?.()
        return { state: 'canceled' }
      }

      const rest = async function* () {
        try {
          yield first.value
          for (;;) {
            const next = await chunks.next()
            if (next.done) {
              return
            }

            yield next.value
          }
        } finally {
          await chunks.return?.()
        }
      }
      const hash = createHash('sha256')
      const report = this.reporter(task)
      const measure = async function* (items: AsyncIterable<Uint8Array>) {
        let done = 0
        for await (const chunk of items) {
          hash.update(chunk)
          done += chunk.length
          report((done / size) * 100)
          yield chunk
        }
      }
      await pipeline(rest(), measure, handle.createWriteStream({ autoClose: true }), { signal })
      if (hash.digest('hex') !== expected) {
        return failed('checksum')
      }

      const name = `model-${expected}.bin`
      await renameWithPatience(temporary, join(folder, name))
      await this.removeOtherModels(name)
      return { state: 'ready' }
    } catch (error) {
      return signal.aborted ? { state: 'canceled' } : failed(problemOf(error))
    } finally {
      await handle?.close().catch(() => {})
      await rm(temporary, REMOVE).catch(() => {})
    }
  }

  private async findModel(): Promise<string | null> {
    const names = await readdir(this.options.folder).catch(() => [])
    return names.find((name) => MODEL_NAME.test(name)) ?? null
  }

  private async removeOtherModels(keep: string): Promise<void> {
    for (const name of await readdir(this.options.folder)) {
      if (MODEL_NAME.test(name) && name !== keep) {
        await rm(join(this.options.folder, name), REMOVE)
      }
    }
  }

  // Each percent once, and never back.
  private reporter(task: DictationProgress['task']): (percent: number) => void {
    let last = -1
    return (value) => {
      const percent = Math.min(100, Math.floor(value))
      if (percent > last) {
        last = percent
        this.options.onProgress({ task, percent })
      }
    }
  }
}

// The next step for the user. Null when dictation is ready.
export function dictationHelp({ engine, model }: DictationStatus, platform: NodeJS.Platform, language: Language): string | null {
  if (engine === 'missing') {
    return translate(language, platform === 'darwin' ? 'dictation.engine.mac' : 'dictation.engine.windows')
  }

  return model === 'missing' ? translate(language, 'dictation.model', { size: Math.round(MODEL_SOURCE.bytes / 1_000_000) }) : null
}

function problemOf(error: unknown): SetupProblem {
  if (error instanceof DownloadError) {
    return 'network'
  }

  return (error as NodeJS.ErrnoException).code === 'ENOSPC' ? 'space' : 'file'
}

const failed = (reason: SetupProblem): DictationSetup => ({ state: 'failed', reason })

// A recognizer invents sentences for silence.
function isSilent(samples: Int16Array): boolean {
  return samples.length < MIN_SAMPLES || samples.every((sample) => Math.abs(sample) < MIN_LOUDNESS)
}

function waveFile(audio: ArrayBuffer): Buffer {
  const header = Buffer.alloc(44)
  header.write('RIFF', 0, 'latin1')
  header.writeUInt32LE(36 + audio.byteLength, 4)
  header.write('WAVEfmt ', 8, 'latin1')
  header.writeUInt32LE(16, 16)
  // Plain samples, one channel, two bytes each.
  header.writeUInt16LE(1, 20)
  header.writeUInt16LE(1, 22)
  header.writeUInt32LE(DICTATION_SAMPLE_RATE, 24)
  header.writeUInt32LE(DICTATION_SAMPLE_RATE * 2, 28)
  header.writeUInt16LE(2, 32)
  header.writeUInt16LE(16, 34)
  header.write('data', 36, 'latin1')
  header.writeUInt32LE(audio.byteLength, 40)
  return Buffer.concat([header, Buffer.from(audio)])
}

async function freeBytes(folder: string): Promise<number> {
  const { bavail, bsize } = await statfs(folder)
  return bavail * bsize
}
