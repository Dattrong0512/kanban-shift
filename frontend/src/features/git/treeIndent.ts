const DEPTH_PADDING_CLASSES = ['pl-1.5', 'pl-4', 'pl-7', 'pl-10', 'pl-13', 'pl-16', 'pl-19', 'pl-22', 'pl-25'] as const

/** The indent of a tree row. Very deep rows stop moving right, so their names stay readable. */
export function depthPaddingClass(depth: number): string {
  return DEPTH_PADDING_CLASSES[Math.max(0, Math.min(DEPTH_PADDING_CLASSES.length - 1, depth))]!
}
