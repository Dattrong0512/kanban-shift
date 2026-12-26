import { SerializeAddon } from '@xterm/addon-serialize'
import { Terminal } from '@xterm/headless'

const SCROLLBACK_LINES = 1000
// A snapshot must fit into one frame with room for the rest of the answer.
const MAX_SNAPSHOT_CHARS = 2 * 1024 * 1024

export interface Snapshot {
  data: string
  cols: number
  rows: number
  // The screen contains exactly the bytes before this offset.
  offset: number
}

// Follows the output of a terminal, so that a client gets the screen when the old bytes are gone.
export class Screen {
  private readonly terminal: Terminal
  private readonly serializer = new SerializeAddon()
  private parsed = 0
  private waiting = 0

  constructor(cols: number, rows: number) {
    this.terminal = new Terminal({ cols, rows, scrollback: SCROLLBACK_LINES, allowProposedApi: true })
    this.terminal.loadAddon(this.serializer)
  }

  // Bytes that were written but are not on the screen yet.
  get pending(): number {
    return this.waiting
  }

  write(data: Buffer, done: () => void): void {
    this.waiting += data.length
    this.terminal.write(data, () => {
      this.waiting -= data.length
      this.parsed += data.length
      done()
    })
  }

  // Waits for the output before it, as the program wrote that for the old size.
  resize(cols: number, rows: number): void {
    this.terminal.write('', () => this.terminal.resize(cols, rows))
  }

  snapshot(): Promise<Snapshot> {
    return new Promise((resolve, reject) => {
      // Everything happens inside the callback: right after it the terminal goes on with newer output.
      this.terminal.write('', () => {
        try {
          resolve({ data: this.serialize(), cols: this.terminal.cols, rows: this.terminal.rows, offset: this.parsed })
        } catch (error) {
          reject(error as Error)
        }
      })
    })
  }

  dispose(): void {
    this.terminal.dispose()
  }

  private serialize(): string {
    const full = this.serializer.serialize()
    return full.length <= MAX_SNAPSHOT_CHARS ? full : this.serializer.serialize({ scrollback: 0 })
  }
}
