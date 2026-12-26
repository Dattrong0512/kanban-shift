import { readFileSync, writeFileSync } from 'node:fs'

const MIN_VISIBLE = 100
export const MIN_SIZE = { width: 720, height: 480 }
const DEFAULT_SIZE = { width: 1360, height: 860 }

export interface Area {
  x: number
  y: number
  width: number
  height: number
}

export interface WindowState {
  bounds: Partial<Area> & { width: number; height: number }
  maximized: boolean
}

// `screens` are the parts of each display that windows can use.
export function readWindowState(file: string, screens: Area[]): WindowState {
  try {
    const { bounds, maximized } = JSON.parse(readFileSync(file, 'utf8')) as WindowState
    const { x, y, width, height } = bounds as Area
    if (![x, y, width, height].every(Number.isSafeInteger) || width < MIN_SIZE.width || height < MIN_SIZE.height) {
      return fallback()
    }

    // The display may be gone since the last time. Then only the size counts.
    const visible = screens.some((screen) => overlap(x, width, screen.x, screen.width) >= MIN_VISIBLE && y >= screen.y && y < screen.y + screen.height - MIN_VISIBLE)
    return { bounds: visible ? { x, y, width, height } : { width, height }, maximized: maximized === true }
  } catch {
    return fallback()
  }
}

export function writeWindowState(file: string, state: WindowState): void {
  try {
    writeFileSync(file, JSON.stringify(state))
  } catch {
    // Only the size of the window is lost.
  }
}

function fallback(): WindowState {
  return { bounds: { ...DEFAULT_SIZE }, maximized: false }
}

function overlap(from: number, length: number, otherFrom: number, otherLength: number): number {
  return Math.min(from + length, otherFrom + otherLength) - Math.max(from, otherFrom)
}
