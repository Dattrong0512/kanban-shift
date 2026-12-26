import { appendFileSync, readFileSync, statSync, writeFileSync } from 'node:fs'

export const MAX_LOG_BYTES = 1024 * 1024

// Only ids, method names, event names and error codes go here.
// Never arguments, environment, input, output, meta or the token.
export type LogFields = Record<string, string | number | boolean | null | undefined>

export class Log {
  private size: number

  constructor(
    private readonly file: string,
    private readonly maxBytes = MAX_LOG_BYTES
  ) {
    this.size = currentSize(file)
  }

  write(event: string, fields: LogFields = {}): void {
    const line = JSON.stringify({ at: new Date().toISOString(), event, ...fields }) + '\n'
    const bytes = Buffer.byteLength(line, 'utf8')
    try {
      if (this.size + bytes > this.maxBytes) {
        this.trim(bytes)
      }

      appendFileSync(this.file, line, { mode: 0o600 })
      this.size += bytes
    } catch {
      // A log that cannot be written must never stop the daemon.
    }
  }

  // Keeps the newer half of the file so it stays under the limit.
  private trim(incoming: number): void {
    const keep = Math.max(0, Math.floor(this.maxBytes / 2) - incoming)
    let text = ''
    try {
      const content = readFileSync(this.file)
      const tail = content.subarray(Math.max(0, content.length - keep)).toString('utf8')
      const newline = tail.indexOf('\n')
      text = newline >= 0 ? tail.slice(newline + 1) : ''
    } catch {
      text = ''
    }

    writeFileSync(this.file, text, { mode: 0o600 })
    this.size = Buffer.byteLength(text, 'utf8')
  }
}

export function errorCode(error: unknown): string {
  if (error && typeof error === 'object') {
    const code = (error as { code?: unknown }).code
    if (typeof code === 'string') {
      return code
    }

    const name = (error as { name?: unknown }).name
    if (typeof name === 'string') {
      return name
    }
  }

  return 'unknown'
}

function currentSize(file: string): number {
  try {
    return statSync(file).size
  } catch {
    return 0
  }
}
