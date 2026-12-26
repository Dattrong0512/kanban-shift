// A program that a session runs: in a pseudo terminal or with plain pipes.
export interface Program {
  readonly pid: number
  write(data: Buffer): void
  resize(cols: number, rows: number): void
  pause(): void
  resume(): void
}

export interface ProgramEvents {
  output(data: Buffer): void
  // The main process ended. The rest of its output may still come.
  ending(): void
  // Comes once, after the last output.
  exited(exitCode: number | null): void
}

export interface ProgramSpec {
  file: string
  args: string[] | string
  cwd: string
  env: Record<string, string>
  cols: number
  rows: number
}

// How long output may still come after the main process ended. A background process that keeps the output open must not hide the exit.
export const LAST_OUTPUT_MS = 5000

// Windows exit codes are unsigned (0xC000013A). The protocol uses the signed form, which fits into 32 bits.
export function toExitCode(code: number | null | undefined): number | null {
  return typeof code === 'number' ? code | 0 : null
}
