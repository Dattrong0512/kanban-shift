import { waitFor } from '@testing-library/react'

/** The diffs on the page. `@pierre/diffs` draws them in a shadow tree, which the usual queries do not see. */
export function diffRoots(within: ParentNode = document): ShadowRoot[] {
  return [...within.querySelectorAll('.diff-code')].flatMap((host) => (host.shadowRoot ? [host.shadowRoot] : []))
}

export interface DrawnLine {
  type: string
  text: string
}

/** The drawn lines from top to bottom, for example `{ type: 'change-addition', text: 'let a = 1' }`. */
export function diffLines(within?: ParentNode): DrawnLine[] {
  return diffRoots(within).flatMap((root) =>
    [...root.querySelectorAll<HTMLElement>('[data-line]')].map((row) => ({ type: row.dataset.lineType ?? '', text: (row.textContent ?? '').replace(/\n$/, '') })),
  )
}

/** Drawing needs the colors, which load in the background. */
export async function drawnLines(within?: ParentNode): Promise<DrawnLine[]> {
  await waitFor(() => {
    if (diffLines(within).length === 0) {
      throw new Error('No diff was drawn yet.')
    }
  }, { timeout: 5000 })
  return diffLines(within)
}
