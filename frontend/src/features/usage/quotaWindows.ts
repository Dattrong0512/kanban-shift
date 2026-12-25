export function windowDisplayLabel(name: string): string {
  const lower = name.trim().toLowerCase()

  if (lower === '7d' || lower.includes('week')) {
    return 'Weekly limit'
  }

  if (lower === '5h' || lower.includes('5-hour') || lower.includes('5 hour')) {
    return '5-hour limit'
  }

  return `${name} limit`
}

export function windowSortRank(name: string): number {
  const lower = name.trim().toLowerCase()

  if (lower === '7d' || lower.includes('week')) {
    return 0
  }

  if (lower === '5h' || lower.includes('5-hour') || lower.includes('5 hour')) {
    return 1
  }

  return 2
}

export function progressTone(usedPercent: number, limited: boolean): 'primary' | 'warning' | 'danger' {
  if (limited || usedPercent >= 95) {
    return 'danger'
  }

  if (usedPercent >= 80) {
    return 'warning'
  }

  return 'primary'
}
