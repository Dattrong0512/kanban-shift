// Keeps the last `capacity` bytes of a stream together with their absolute offsets.
export class RingBuffer {
  private readonly buffer: Buffer
  private end = 0

  constructor(readonly capacity: number) {
    this.buffer = Buffer.alloc(capacity)
  }

  get endOffset(): number {
    return this.end
  }

  get startOffset(): number {
    return Math.max(0, this.end - this.capacity)
  }

  append(data: Buffer): void {
    if (data.length === 0) {
      return
    }

    let source = data
    if (source.length > this.capacity) {
      this.end += source.length - this.capacity
      source = source.subarray(source.length - this.capacity)
    }

    const position = this.end % this.capacity
    const first = Math.min(source.length, this.capacity - position)
    source.copy(this.buffer, position, 0, first)
    if (first < source.length) {
      source.copy(this.buffer, 0, first)
    }

    this.end += source.length
  }

  // Returns a copy of the bytes from `from` to the end, or null when they are no longer kept.
  read(from: number): Buffer | null {
    if (!Number.isInteger(from) || from < this.startOffset || from > this.end) {
      return null
    }

    const length = this.end - from
    const out = Buffer.allocUnsafe(length)
    if (length === 0) {
      return out
    }

    const position = from % this.capacity
    const first = Math.min(length, this.capacity - position)
    this.buffer.copy(out, 0, position, position + first)
    if (first < length) {
      this.buffer.copy(out, first, 0, length - first)
    }

    return out
  }
}
