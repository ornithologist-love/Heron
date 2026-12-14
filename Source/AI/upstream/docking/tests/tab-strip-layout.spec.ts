// Anchor: packages/docking/docs/external-plugin-guide.md
import { describe, expect, it } from 'vitest'
import { tabStripLayout } from '../src/client/tab-strip-layout.ts'

describe('tab viewport allocation', () => {
  it('keeps every tab usable and prioritizes the active tab while respecting the viewport budget', () => {
    for (const available of [39, 137, 413, 917]) {
      for (const count of [1, 3, 17]) {
        for (const hasActive of [false, true]) {
          const layout = tabStripLayout(available, count, hasActive)
          expect(Number.isFinite(layout.width)).toBe(true)
          expect(layout.width).toBeGreaterThan(0)
          if (hasActive) expect(layout.activeWidth).toBeGreaterThanOrEqual(layout.width - 1e-6)
          const occupied = layout.width * (count - Number(hasActive)) + layout.activeWidth
          if (!layout.overflow) expect(occupied).toBeLessThanOrEqual(available + .5)
          else expect(occupied).toBeGreaterThan(available)
        }
      }
    }
  })

  it('compresses before overflowing and restores space as tabs close', () => {
    const sparse = tabStripLayout(511, 2, true)
    const crowded = tabStripLayout(511, 7, true)
    expect(crowded.overflow).toBe(false)
    expect(crowded.width).toBeLessThan(sparse.width)
    expect(crowded.activeWidth).toBeLessThanOrEqual(sparse.activeWidth)
    expect(tabStripLayout(511, 47, true).overflow).toBe(true)
  })

  it('allocates nothing for an empty pane', () => {
    const empty = tabStripLayout(357, 0, false)
    expect(empty.width + empty.activeWidth).toBe(0)
    expect(empty.overflow).toBe(false)
  })
})
