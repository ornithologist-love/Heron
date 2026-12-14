/** Distribute the measured tab viewport; trailing actions are outside this budget. */
export function tabStripLayout(available: number, count: number, hasActive: boolean) {
  if (count === 0) return { width: 0, activeWidth: 0, overflow: false }
  const preferred = 160, minimum = 32, activeMinimum = 88
  const shared = Math.min(preferred, available / count)
  const activeWidth = hasActive
    ? Math.max(minimum, Math.min(preferred, Math.max(shared, Math.min(activeMinimum, available))))
    : 0
  const others = count - Number(hasActive)
  const width = others > 0 ? Math.max(minimum, Math.min(preferred, (available - activeWidth) / others)) : activeWidth
  return { width, activeWidth, overflow: width * others + activeWidth > available + .5 }
}

export function tabDensity(width: number): 'full' | 'compact' | 'tight' | 'icon' {
  return width >= 112 ? 'full' : width >= 64 ? 'compact' : width >= 48 ? 'tight' : 'icon'
}
