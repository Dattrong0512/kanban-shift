/// <reference types="node" />
import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

const here = dirname(fileURLToPath(import.meta.url))
const css = readFileSync(resolve(here, 'index.css'), 'utf8')

function extractBlock(source: string, selector: string): Record<string, string> {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  const match = new RegExp(`${escaped}\\s*\\{([\\s\\S]*?)\\}`).exec(source)

  if (!match || !match[1]) {
    throw new Error(`CSS block "${selector}" not found in index.css`)
  }

  const tokens: Record<string, string> = {}
  const body = match[1].replace(/\/\*[\s\S]*?\*\//g, '')

  for (const line of body.split(';')) {
    const trimmed = line.trim()

    if (!trimmed.startsWith('--')) {
      continue
    }

    const colon = trimmed.indexOf(':')

    if (colon === -1) {
      continue
    }

    const name = trimmed.slice(0, colon).trim()
    const value = trimmed.slice(colon + 1).trim()
    tokens[name] = value
  }

  return tokens
}

function token(tokens: Record<string, string>, name: string): string {
  const value = tokens[name]

  if (!value) {
    throw new Error(`Token "${name}" is missing from index.css`)
  }

  return value
}

function linearize(channel: number): number {
  const srgb = channel / 255

  if (srgb <= 0.04045) {
    return srgb / 12.92
  }

  return ((srgb + 0.055) / 1.055) ** 2.4
}

function relativeLuminance(hex: string): number {
  const normalized = hex.trim()

  if (!/^#[0-9a-fA-F]{6}$/.test(normalized)) {
    throw new Error(`Expected 6-digit hex colour, received "${hex}"`)
  }

  const value = Number.parseInt(normalized.slice(1), 16)
  const r = linearize((value >> 16) & 255)
  const g = linearize((value >> 8) & 255)
  const b = linearize(value & 255)

  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}

function contrastRatio(foregroundHex: string, backgroundHex: string): number {
  const l1 = relativeLuminance(foregroundHex)
  const l2 = relativeLuminance(backgroundHex)
  const lighter = Math.max(l1, l2)
  const darker = Math.min(l1, l2)
  return (lighter + 0.05) / (darker + 0.05)
}

const lightTokens = extractBlock(css, ':root')
const darkTokens = extractBlock(css, '.dark')
const themeTokens = extractBlock(css, '@theme inline')

const SURFACES = ['--background', '--surface', '--card', '--muted'] as const
const INPUT_SURFACES = ['--card', '--background', '--surface', '--muted'] as const
const STATUS_TOKENS = ['--status-success', '--status-danger', '--status-warning', '--status-running'] as const

const THEMES = [
  { name: 'light (Claude white :root)', tokens: lightTokens },
  { name: 'dark (warm charcoal .dark)', tokens: darkTokens },
] as const

describe('WCAG 2.x design token contrast', () => {
  for (const { name, tokens } of THEMES) {
    describe(name, () => {
      it('meets >= 4.5:1 for primary and muted foreground text on all surfaces', () => {
        for (const bg of SURFACES) {
          for (const fg of ['--foreground', '--muted-foreground'] as const) {
            const fgHex = token(tokens, fg)
            const bgHex = token(tokens, bg)
            const ratio = contrastRatio(fgHex, bgHex)
            expect(ratio, `${name}: ${fg} (${fgHex}) on ${bg} (${bgHex}) = ${ratio.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5)
          }
        }
      })

      it('meets >= 4.5:1 for primary button text and accent links', () => {
        const primaryFg = token(tokens, '--primary-foreground')
        const primary = token(tokens, '--primary')
        const buttonRatio = contrastRatio(primaryFg, primary)
        expect(
          buttonRatio,
          `${name}: --primary-foreground (${primaryFg}) on --primary (${primary}) = ${buttonRatio.toFixed(2)}:1`,
        ).toBeGreaterThanOrEqual(4.5)

        const linkHex = token(tokens, '--link')

        for (const bg of SURFACES) {
          const bgHex = token(tokens, bg)
          const linkRatio = contrastRatio(linkHex, bgHex)
          expect(linkRatio, `${name}: --link (${linkHex}) on ${bg} (${bgHex}) = ${linkRatio.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5)
        }
      })

      it('meets >= 4.5:1 for status text and >= 3.0:1 for status icons on all surfaces', () => {
        for (const bg of SURFACES) {
          const bgHex = token(tokens, bg)

          for (const status of STATUS_TOKENS) {
            const statusHex = token(tokens, status)
            const ratio = contrastRatio(statusHex, bgHex)
            expect(ratio, `${name}: ${status} (${statusHex}) on ${bg} (${bgHex}) = ${ratio.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5)
            expect(ratio).toBeGreaterThanOrEqual(3.0)
          }
        }
      })

      it('meets >= 3.0:1 for input borders, focus rings, and subtle icons', () => {
        const inputHex = token(tokens, '--input')

        for (const bg of INPUT_SURFACES) {
          const bgHex = token(tokens, bg)
          const borderRatio = contrastRatio(inputHex, bgHex)
          expect(borderRatio, `${name}: --input (${inputHex}) on ${bg} (${bgHex}) = ${borderRatio.toFixed(2)}:1`).toBeGreaterThanOrEqual(3.0)
        }

        const ringHex = token(tokens, '--ring')
        const subtleHex = token(tokens, '--subtle-foreground')

        for (const bg of SURFACES) {
          const bgHex = token(tokens, bg)
          const ringRatio = contrastRatio(ringHex, bgHex)
          expect(ringRatio, `${name}: --ring (${ringHex}) on ${bg} (${bgHex}) = ${ringRatio.toFixed(2)}:1`).toBeGreaterThanOrEqual(3.0)

          const subtleRatio = contrastRatio(subtleHex, bgHex)
          expect(
            subtleRatio,
            `${name}: --subtle-foreground (${subtleHex}) on ${bg} (${bgHex}) = ${subtleRatio.toFixed(2)}:1`,
          ).toBeGreaterThanOrEqual(3.0)
        }
      })
    })
  }

  it('defines Claude light canvas, Inter typography, radii, shadows, and layout tokens without a status bar', () => {
    expect(lightTokens['--background']).toBe('#FFFFFF')
    expect(lightTokens['--surface']).toBe('#F9F8F6')
    expect(lightTokens['--card']).toBe('#FFFFFF')
    expect(lightTokens['--muted']).toBe('#F3F2EE')
    expect(lightTokens['--border']).toBe('#E8E6E0')
    expect(lightTokens['--foreground']).toBe('#1A1918')

    expect(lightTokens['--layout-topbar']).toBe('52px')
    expect(lightTokens['--layout-rail']).toBe('64px')
    expect(lightTokens['--layout-column']).toBe('296px')
    expect(lightTokens['--layout-statusbar']).toBeUndefined()

    expect(themeTokens['--font-sans']).toContain('Inter')
    expect(themeTokens['--font-serif']).toContain('Inter')
    expect(themeTokens['--font-mono']).toContain('JetBrains Mono')
    expect(themeTokens['--radius-card']).toBe('12px')
    expect(themeTokens['--radius-input']).toBe('10px')
    expect(themeTokens['--radius-pill']).toBe('9999px')
    expect(themeTokens['--radius-dialog']).toBe('16px')
    expect(lightTokens['--shadow-card']).toBe('0 1px 2px rgb(28 27 24 / 0.04)')
    expect(lightTokens['--shadow-card-drag']).toBe('0 8px 24px rgb(28 27 24 / 0.10)')
  })
})
