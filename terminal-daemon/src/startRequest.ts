import { accessSync, constants, statSync } from 'node:fs'
import { delimiter, resolve } from 'node:path'
import { isValidSessionId, RequestError } from './protocol'
import type { SessionSpec } from './session'

const MAX_META_BYTES = 16 * 1024
const MAX_SIZE = 1000

export type Params = Record<string, unknown>

export function readStart(params: Params): SessionSpec {
  const { kind, file, cwd } = params
  if (kind !== 'pty' && kind !== 'process') {
    throw invalid('kind')
  }

  const spec: SessionSpec = {
    sessionId: readSessionId(params),
    kind,
    file: readText(file, 'file'),
    args: readArguments(params.args),
    cwd: readText(cwd, 'cwd'),
    env: readEnvironment(params.env),
    cols: readSize(params.cols ?? 80, 'cols'),
    rows: readSize(params.rows ?? 24, 'rows'),
    owner: params.owner === undefined || params.owner === null ? null : readSessionId({ sessionId: params.owner }),
    meta: params.meta === undefined || params.meta === null ? null : readMeta(params.meta)
  }
  // node-pty leaves a thread and a console behind when the folder is wrong.
  if (!isFolder(spec.cwd)) {
    throw new RequestError('start_failed', 'The working folder does not exist.')
  }

  // On macOS node-pty starts a helper first, so a wrong program would look like one that ended at once.
  if (process.platform !== 'win32' && !isProgram(spec)) {
    throw new RequestError('start_failed', 'The program does not exist or may not run.')
  }

  return spec
}

export function readSessionId(params: Params): string {
  if (!isValidSessionId(params.sessionId)) {
    throw invalid('sessionId')
  }

  return params.sessionId
}

export function readSize(value: unknown, name: string): number {
  if (!Number.isInteger(value) || (value as number) < 1 || (value as number) > MAX_SIZE) {
    throw invalid(name)
  }

  return value as number
}

export function readMeta(value: unknown): string {
  if (typeof value !== 'string') {
    throw invalid('meta')
  }

  if (Buffer.byteLength(value, 'utf8') > MAX_META_BYTES) {
    throw new RequestError('too_large', 'The data of a session is at most 16 KiB.')
  }

  return value
}

export function readOffset(value: unknown): number {
  if (value === undefined || value === null) {
    return 0
  }

  if (!Number.isSafeInteger(value) || (value as number) < 0) {
    throw invalid('afterOffset')
  }

  return value as number
}

function readText(value: unknown, name: string): string {
  if (typeof value !== 'string' || value === '' || value.includes('\0')) {
    throw invalid(name)
  }

  return value
}

function readArguments(value: unknown): string[] | string {
  if (typeof value === 'string') {
    if (process.platform !== 'win32' || value.includes('\0')) {
      throw invalid('args')
    }

    return value
  }

  if (!Array.isArray(value) || value.some((item) => typeof item !== 'string' || item.includes('\0'))) {
    throw invalid('args')
  }

  return value as string[]
}

function readEnvironment(value: unknown): Record<string, string> {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    throw invalid('env')
  }

  for (const [key, text] of Object.entries(value)) {
    if (key === '' || typeof text !== 'string' || `${key}${text}`.includes('\0')) {
      throw invalid('env')
    }
  }

  return value as Record<string, string>
}

function isFolder(path: string): boolean {
  try {
    return statSync(path).isDirectory()
  } catch {
    return false
  }
}

function isProgram({ file, cwd, env }: SessionSpec): boolean {
  const folders = file.includes('/') ? [cwd] : (env.PATH ?? '').split(delimiter).map((folder) => resolve(cwd, folder))
  return folders.some((folder) => {
    const path = resolve(folder, file)
    try {
      accessSync(path, constants.X_OK)
      return statSync(path).isFile()
    } catch {
      return false
    }
  })
}

// Names the field only. Its value could be a secret.
function invalid(name: string): RequestError {
  return new RequestError('invalid', `"${name}" is wrong.`)
}
