// The DOM renderer uses classes for palette colors but inline styles for 24-bit colors.
// Choose the closest xterm cube or grayscale entry without depending on theme colors 0–15.
function paletteIndex(red: number, green: number, blue: number): number {
  const level = (v: number) => v < 48 ? 0 : Math.max(1, Math.min(5, Math.round((v - 55) / 40)))
  const value = (i: number) => i === 0 ? 0 : 55 + i * 40
  const error = (r: number, g: number, b: number) => (red - r) ** 2 + (green - g) ** 2 + (blue - b) ** 2
  const r = level(red)
  const g = level(green)
  const b = level(blue)
  const gray = Math.max(0, Math.min(23, Math.round(((red + green + blue) / 3 - 8) / 10)))
  const intensity = 8 + gray * 10
  return error(intensity, intensity, intensity) < error(value(r), value(g), value(b))
    ? 232 + gray
    : 16 + r * 36 + g * 6 + b
}

export class TerminalPalette {
  private pending = ''

  reset(): void {
    this.pending = ''
  }

  convert(chunk: string): string {
    const data = this.pending + chunk
    this.pending = ''
    const last = data.lastIndexOf('\x1b')
    if (last === -1) {
      return data
    }

    // A color control can span output frames. Never retain more than a bounded CSI.
    if (data.length - last <= 128 && /^(?:\[[\d;:]*)?$/.test(data.slice(last + 1))) {
      this.pending = data.slice(last)
    }

    // eslint-disable-next-line no-control-regex
    return data.slice(0, data.length - this.pending.length).replace(/\x1b\[([\d;:]+)m/g, (control, params: string) => {
      if (!params.includes('8')) {
        return control
      }

      const mapped = params.replace(
        /(^|;)(38|48|58)(?:;5;\d+|(?:;2;|:2:(?:\d*:)?)(\d{1,3})[;:](\d{1,3})[;:](\d{1,3}))(?=;|$)/g,
        (match, separator, target, red, green, blue) =>
          red === undefined ? match : separator + target + ';5;' + paletteIndex(+red, +green, +blue),
      )
      return '\x1b[' + mapped + 'm'
    })
  }
}
