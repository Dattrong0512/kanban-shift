import { say, text, type Text } from './text'

// An error that the user can read, with what to do about it. `message` and `hint` are English; the page shows them in the language of the user.
export class Problem extends Error {
  readonly hint: string

  constructor(
    readonly what: Text,
    readonly how: Text
  ) {
    super(say('en', what))
    this.hint = say('en', how)
  }
}

export function toProblem(error: unknown): Problem {
  if (error instanceof Problem) {
    return error
  }

  return new Problem(text('problem.start'), error instanceof Error ? error.message : text('problem.again'))
}
