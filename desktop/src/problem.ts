// An error that the user can read, with what to do about it.
export class Problem extends Error {
  constructor(
    message: string,
    readonly hint: string
  ) {
    super(message)
  }
}

export function toProblem(error: unknown): Problem {
  if (error instanceof Problem) {
    return error
  }

  return new Problem('KanbanShift could not start.', error instanceof Error ? error.message : 'Try again.')
}
