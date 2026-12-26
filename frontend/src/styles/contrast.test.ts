/// <reference types="node" />
import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'
import { CODE_COLORS } from '../features/git/diffTheme'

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
const DIFF_SURFACES = ['--diff-add-bg', '--diff-del-bg'] as const
const CODE_SURFACES = ['--background', '--card', ...DIFF_SURFACES, '--diff-add-word', '--diff-del-word'] as const
const STATUS_TOKENS = ['--status-success', '--status-danger', '--status-warning', '--status-running', '--column-explain', '--column-plan'] as const

const THEMES = [
  { name: 'light (:root)', tokens: lightTokens, code: CODE_COLORS.light },
  { name: 'dark (.dark)', tokens: darkTokens, code: CODE_COLORS.dark },
] as const

describe('WCAG 2.x design token contrast', () => {
  for (const { name, tokens, code } of THEMES) {
    describe(name, () => {
      it('meets >= 4.5:1 for primary, body prose, and muted foreground text on all surfaces', () => {
        for (const bg of SURFACES) {
          for (const fg of ['--foreground', '--text-normal', '--muted-foreground'] as const) {
            const fgHex = token(tokens, fg)
            const bgHex = token(tokens, bg)
            const ratio = contrastRatio(fgHex, bgHex)
            expect(ratio, `${name}: ${fg} (${fgHex}) on ${bg} (${bgHex}) = ${ratio.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5)
          }
        }
      })

      it('meets >= 4.5:1 for code text on diff add and delete backgrounds', () => {
        for (const bg of DIFF_SURFACES) {
          for (const fg of ['--foreground', '--text-normal'] as const) {
            const fgHex = token(tokens, fg)
            const bgHex = token(tokens, bg)
            const ratio = contrastRatio(fgHex, bgHex)
            expect(ratio, `${name}: ${fg} (${fgHex}) on ${bg} (${bgHex}) = ${ratio.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5)
          }
        }
      })

      it('meets >= 4.5:1 for every code color on plain, changed and highlighted lines', () => {
        const { background, ...colors } = code
        expect(background).toBe(token(tokens, '--background'))
        expect(colors.text).toBe(token(tokens, '--foreground'))

        for (const bg of CODE_SURFACES) {
          for (const [fg, color] of Object.entries(colors)) {
            const ratio = contrastRatio(color, token(tokens, bg))
            expect(ratio, `${name}: ${fg} on ${bg} = ${ratio.toFixed(2)}:1`).toBeGreaterThanOrEqual(4.5)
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

      it('meets >= 4.5:1 for text and >= 3.0:1 for step icons on the tinted board headers', () => {
        const heads = {
          '--tint-blue': '--column-explain',
          '--tint-violet': '--column-plan',
          '--tint-amber': '--status-warning',
          '--tint-teal': '--status-running',
          '--tint-green': '--status-success',
        }

        for (const [tint, icon] of Object.entries(heads)) {
          expect(contrastRatio(token(tokens, '--foreground'), token(tokens, tint)), `${name}: text on ${tint}`).toBeGreaterThanOrEqual(4.5)
          expect(contrastRatio(token(tokens, icon), token(tokens, tint)), `${name}: ${icon} on ${tint}`).toBeGreaterThanOrEqual(3.0)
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

  it('defines neutral grays without an accent color, diff tokens, radii, shadows, and layout tokens', () => {
    const expected = {
      light: { '--background': '#FFFFFF', '--surface': '#F6F6F6', '--card': '#FFFFFF', '--muted': '#EBEBEB', '--border': '#E2E2E2', '--foreground': '#171717', '--text-normal': '#262626', '--muted-foreground': '#5A5A5A', '--primary': '#1F1F1F', '--diff-add-bg': '#DDF3D8', '--diff-add-gutter': '#C5E8BC', '--diff-add-word': '#A9DB9B', '--diff-del-bg': '#FFDEDE', '--diff-del-gutter': '#FFC9C9', '--diff-del-word': '#FFBABA' },
      dark: { '--background': '#171717', '--surface': '#1F1F1F', '--card': '#242424', '--muted': '#2D2D2D', '--border': '#343434', '--foreground': '#EDEDED', '--text-normal': '#D9D9D9', '--muted-foreground': '#A8A8A8', '--primary': '#E6E6E6', '--diff-add-bg': '#20361D', '--diff-add-gutter': '#2A4A26', '--diff-add-word': '#2D4D28', '--diff-del-bg': '#4B1C1C', '--diff-del-gutter': '#5E2323', '--diff-del-word': '#7A2C2C' },
    }
    expect(lightTokens).toMatchObject(expected.light)
    expect(darkTokens).toMatchObject(expected.dark)

    // A gray has the same red, green and blue.
    for (const tokens of [lightTokens, darkTokens]) {
      for (const name of [...SURFACES, '--border', '--foreground', '--primary', '--ring']) {
        expect(token(tokens, name), name).toMatch(/^#(..)\1\1$/)
      }
    }

    expect(lightTokens).toMatchObject({ '--layout-rail': '48px', '--layout-sidebar': '248px', '--layout-column': '280px', '--layout-statusbar': '28px' })
    expect(lightTokens['--layout-topbar']).toBeUndefined()

    expect(themeTokens['--font-sans']).toContain('Inter')
    expect(themeTokens['--font-serif']).toContain('Inter')
    expect(themeTokens['--font-mono']).toContain('JetBrains Mono')
    expect(themeTokens).toMatchObject({ '--radius-control': '6px', '--radius-card': '8px', '--radius-input': '8px', '--radius-pill': '9999px', '--radius-dialog': '12px' })
    expect(lightTokens['--shadow-card']).toBe('0 1px 2px rgb(0 0 0 / 0.04)')
    expect(lightTokens['--shadow-card-drag']).toBe('0 8px 24px rgb(0 0 0 / 0.10)')
  })
})
