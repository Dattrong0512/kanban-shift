// The command line program of whisper.cpp, which the user installs. It works without a network.
import { spawn } from 'node:child_process'
import { constants } from 'node:fs'
import { access, open, stat } from 'node:fs/promises'
import { delimiter, isAbsolute, join } from 'node:path'
import type { BackendCommand } from './backend'
import type { Language } from './contract'

const PROGRAM = process.platform === 'win32' ? 'whisper-cli.exe' : 'whisper-cli'
// An app that starts from the Dock does not get the PATH of the shell. These are the folders of Homebrew.
const MORE_FOLDERS = process.platform === 'darwin' ? ['/opt/homebrew/bin', '/usr/local/bin'] : []

// The first bytes of a model file, and the smallest vocabulary of a model for more languages than English.
const MODEL_MARK = 0x67676d6c
const MULTILINGUAL_WORDS = 51_865

const MAX_OUTPUT_BYTES = 1024 * 1024
const ERROR_LINE = '\nerror: '
const ENVIRONMENT = ['PATH', 'SystemRoot', 'windir', 'TEMP', 'TMP', 'TMPDIR', 'HOME', 'USERPROFILE', 'LOCALAPPDATA', 'APPDATA', 'ProgramData', 'NUMBER_OF_PROCESSORS', 'LANG']

export async function findEngine(environment: NodeJS.ProcessEnv = process.env, moreFolders: readonly string[] = MORE_FOLDERS): Promise<BackendCommand | null> {
  const folders = [...(environment.PATH ?? '').split(delimiter).map((folder) => folder.replace(/^"|"$/g, '')), ...moreFolders]
  // Never a relative folder: it would depend on where the app started.
  for (const folder of folders.filter(isAbsolute)) {
    const file = join(folder, PROGRAM)
    if (await isProgram(file)) {
      return { file, args: [] }
    }
  }

  return null
}

export async function checkModel(path: string): Promise<'ok' | 'format' | 'language'> {
  const file = await open(path)
  try {
    const start = Buffer.alloc(8)
    const { bytesRead } = await file.read(start, 0, start.length, 0)
    if (bytesRead < start.length || start.readUInt32LE(0) !== MODEL_MARK) {
      return 'format'
    }

    return start.readInt32LE(4) >= MULTILINGUAL_WORDS ? 'ok' : 'language'
  } finally {
    await file.close()
  }
}

export interface Recognition {
  engine: BackendCommand
  // The program works in this folder, and `model` and `audio` are names inside it. On Windows it may not be able to
  // read a full path with the letters of a user name in it.
  folder: string
  model: string
  audio: string
  language: Language
  signal: AbortSignal
  limitMs: number
  onProgress(percent: number): void
}

// The text. Rejects when the program fails, writes too much, takes too long or is canceled, and only after it ended.
export function recognize({ engine, folder, model, audio, language, signal, limitMs, onProgress }: Recognition): Promise<string> {
  return new Promise((resolve, reject) => {
    const args = ['-m', model, '-f', audio, '-l', language, '--no-timestamps', '--no-prints', '--print-progress']
    const child = spawn(engine.file, [...engine.args, ...args], { cwd: folder, env: engineEnvironment(), stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true })
    const stop = AbortSignal.any([signal, AbortSignal.timeout(limitMs)])
    const kill = () => void child.kill('SIGKILL')
    stop.addEventListener('abort', kill, { once: true })
    if (stop.aborted) {
      kill()
    }

    const parts: Buffer[] = []
    let size = 0
    child.stdout.on('data', (part: Buffer) => {
      size += part.length
      if (size > MAX_OUTPUT_BYTES) {
        kill()
        return
      }

      parts.push(part)
    })
    // Its messages can quote the speech, so they are only searched for the progress and for a line with an error.
    // An option that the program does not know, or a sound that it cannot read, still ends with 0.
    let complained = false
    let end = '\n'
    child.stderr.on('data', (part: Buffer) => {
      const message = part.toString('latin1')
      complained ||= (end + message).includes(ERROR_LINE)
      end = (end + message).slice(-ERROR_LINE.length)
      const percent = /progress\s*=\s*(\d{1,3})%/.exec(message)?.[1]
      if (percent !== undefined) {
        onProgress(Number(percent))
      }
    })

    let broken = false
    child.on('error', () => (broken = true))
    child.on('close', (code) => {
      stop.removeEventListener('abort', kill)
      if (broken || complained || code !== 0 || stop.aborted || size > MAX_OUTPUT_BYTES) {
        reject(new Error('The recognizer did not finish.'))
        return
      }

      // Whole characters: a part can end inside one. NFC, because the page and its search expect one character for one letter.
      resolve(Buffer.concat(parts).toString('utf8').replaceAll('[BLANK_AUDIO]', ' ').replace(/\s+/g, ' ').trim().normalize('NFC'))
    })
  })
}

// Only what a program needs to run. Tokens in the environment of the app are not its business.
function engineEnvironment(): NodeJS.ProcessEnv {
  return Object.fromEntries(ENVIRONMENT.flatMap((name) => (process.env[name] === undefined ? [] : [[name, process.env[name]]])))
}

async function isProgram(file: string): Promise<boolean> {
  try {
    await access(file, constants.X_OK)
    return (await stat(file)).isFile()
  } catch {
    return false
  }
}
