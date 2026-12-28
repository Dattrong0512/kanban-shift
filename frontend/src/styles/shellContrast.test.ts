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

    tokens[trimmed.slice(0, colon).trim()] = trimmed.slice(colon + 1).trim()
  }

  return tokens
}

function linearize(channel: number): number {
  const srgb = channel / 255
  return srgb <= 0.04045 ? srgb / 12.92 : ((srgb + 0.055) / 1.055) ** 2.4
}

function luminance(hex: string): number {
  const normalized = hex.trim()

  if (!/^#[0-9a-fA-F]{6}$/.test(normalized)) {
    throw new Error(`Expected 6-digit hex colour, received "${hex}"`)
  }

  const value = Number.parseInt(normalized.slice(1), 16)
  return (
    0.2126 * linearize((value >> 16) & 255) +
    0.7152 * linearize((value >> 8) & 255) +
    0.0722 * linearize(value & 255)
  )
}

function contrast(a: string, b: string): number {
  const l1 = luminance(a)
  const l2 = luminance(b)
  return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05)
}

describe('warm-white shell tokens and contrast', () => {
  const light = extractBlock(css, ':root')
  const dark = extractBlock(css, '.dark')

  const required = [
    '--shell-sidebar-bg',
    '--shell-topbar-bg',
    '--shell-active-bg',
    '--shell-active-fg',
    '--shell-hover-bg',
    '--shell-divider',
    '--shell-text',
    '--shell-muted-fg',
  ] as const

  it('defines all shell tokens in both light and dark themes', () => {
    for (const key of required) {
      expect(light[key], `light ${key}`).toBeDefined()
      expect(dark[key], `dark ${key}`).toBeDefined()
    }
  })

  it('uses warm-white sidebar/topbar and subtle muted violet active row in light theme', () => {
    expect(luminance(light['--shell-sidebar-bg']!)).toBeGreaterThan(0.9)
    expect(luminance(light['--shell-topbar-bg']!)).toBeGreaterThan(0.94)
    expect(light['--shell-active-bg']).not.toBe(light['--shell-sidebar-bg'])
    expect(light['--shell-divider']).not.toBe(light['--shell-sidebar-bg'])
  })

  it('meets >= 4.5:1 text contrast on sidebar, topbar, hover, and active row in both themes', () => {
    for (const [label, tokens] of [
      ['light', light],
      ['dark', dark],
    ] as const) {
      for (const bg of ['--shell-sidebar-bg', '--shell-topbar-bg', '--shell-hover-bg'] as const) {
        expect(
          contrast(tokens['--shell-text']!, tokens[bg]!),
          `${label}: --shell-text on ${bg}`,
        ).toBeGreaterThanOrEqual(4.5)
        expect(
          contrast(tokens['--shell-muted-fg']!, tokens[bg]!),
          `${label}: --shell-muted-fg on ${bg}`,
        ).toBeGreaterThanOrEqual(4.5)
      }

      expect(
        contrast(tokens['--shell-active-fg']!, tokens['--shell-active-bg']!),
        `${label}: --shell-active-fg on --shell-active-bg`,
      ).toBeGreaterThanOrEqual(4.5)
    }
  })

  it('scopes a pure-white chat canvas override to light theme without altering dark theme', () => {
    expect(light['--card']?.toUpperCase()).toBe('#FFFFFF')
    expect(css).toMatch(
      /:root:not\(\.dark\)\s*\[data-chat-canvas=['"]true['"]\][\s\S]*?\.project-chat-root\s*\{[\s\S]*?background:\s*var\(--card\);/,
    )
    expect(css).not.toMatch(/(?<!:not\()\.dark\s+[^{}]*\[data-chat-canvas=/)
  })
})
