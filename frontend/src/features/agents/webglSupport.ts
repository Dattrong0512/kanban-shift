let cached: boolean | null = null

function openContext(createCanvas: () => HTMLCanvasElement, attributes?: WebGLContextAttributes): boolean {
  const context = createCanvas().getContext('webgl2', attributes)

  if (!context) {
    return false
  }

  context.getExtension('WEBGL_lose_context')?.loseContext()
  return true
}

/** True when WebGL is available but drawn by the CPU, which is far slower than the DOM renderer. */
export function detectSoftwareWebgl(createCanvas: () => HTMLCanvasElement): boolean {
  try {
    return !openContext(createCanvas, { failIfMajorPerformanceCaveat: true }) && openContext(createCanvas)
  } catch {
    return false
  }
}

/** Checked once per page: the graphics setup does not change while the app is open. */
export function usesSoftwareWebgl(): boolean {
  cached ??= detectSoftwareWebgl(() => document.createElement('canvas'))
  return cached
}
